const { app, constants, core, imaging } = require("photoshop");
const { storage, entrypoints } = require("uxp");

// Protocol shared with Winky (src/PhotoshopTransfer.cs and src/PhotoshopShortcut.cs).
const clipboardHeader = "Winky Photoshop 2";
const transferPath = /^file:\/\/\/[a-z]:\/(?:[^/?#\r\n]+\/)*Winky\/Photoshop\/[0-9a-f]{32}\/$/i;
const readyFile = "ready-paste.txt";
const requestFile = "request-paste.txt";
const maxPixels = 50000000;

const button = document.getElementById("paste");
const dot = document.getElementById("dot");
const message = document.getElementById("message");

function setStatus(text, connected) {
    message.textContent = text;
    if (connected !== undefined)
        dot.className = connected ? "dot on" : "dot";
}

function getTransferUrl(text) {
    const lines = text.trim().split(/\r?\n/);
    if (lines.length !== 2 || lines[0] !== clipboardHeader || !transferPath.test(lines[1]))
        throw new Error("In Winky, click Copy for Photoshop on a Remove background result.");

    // The reference comes from the clipboard: accept only local transfers with the expected names.
    const segments = lines[1].slice(8).split("/");
    if (!segments.every(segment => {
        const decoded = decodeURIComponent(segment);
        return decoded !== "." && decoded !== ".." && !/[\\/\u0000]/.test(decoded);
    }))
        throw new Error("Invalid Winky reference.");
    return lines[1];
}

function readMask(buffer) {
    if (buffer.byteLength < 8)
        throw new Error("Incomplete mask. Copy it again from Winky.");
    const header = new DataView(buffer);
    const width = header.getUint32(0, true);
    const height = header.getUint32(4, true);
    const count = width * height;
    if (!width || !height || count > maxPixels || buffer.byteLength !== count + 8)
        throw new Error("Invalid mask. Copy it again from Winky.");
    return { width, height, pixels: new Uint8Array(buffer, 8, count) };
}

async function getTransfer() {
    const content = await navigator.clipboard.getContent();
    return readTransfer(typeof content?.["text/plain"] === "string" ? content["text/plain"] : "");
}

async function readTransfer(text) {
    const url = getTransferUrl(text);
    try {
        const folder = await storage.localFileSystem.getEntryWithUrl(url);
        const photo = await folder.getEntry("photo.png");
        const maskFile = await folder.getEntry("mask.bin");
        const buffer = await maskFile.read({ format: storage.formats.binary });
        return { photo, mask: readMask(buffer) };
    } catch (error) {
        console.error(error);
        throw new Error("The transfer files are gone. Copy again from Winky.");
    }
}

async function insertTransfer(targetId, { photo, mask }) {
    await core.executeAsModal(async ({ hostControl }) => {
        const target = Array.from(app.documents).find(document => document.id === targetId);
        if (!target)
            throw new Error("The target document was closed.");

        const existingIds = new Set(Array.from(app.documents, document => document.id));
        const source = await app.open(photo);
        const temporary = !existingIds.has(source.id);
        if (temporary)
            await hostControl.registerAutoCloseDocument(source.id);

        let pixels;
        let maskData;
        try {
            if (source.width !== mask.width || source.height !== mask.height)
                throw new Error("The photo and mask have different sizes.");

            const bounds = {
                left: Math.floor((target.width - mask.width) / 2),
                top: Math.floor((target.height - mask.height) / 2)
            };
            const image = await imaging.getPixels({
                documentID: source.id,
                layerID: source.layers[0].id,
                colorSpace: "RGB",
                colorProfile: "sRGB IEC61966-2.1",
                componentSize: 8,
                applyAlpha: false
            });
            pixels = image.imageData;
            maskData = await imaging.createImageDataFromBuffer(mask.pixels, {
                width: mask.width,
                height: mask.height,
                components: 1,
                chunky: false,
                colorSpace: "Grayscale",
                colorProfile: "Gray Gamma 2.2"
            });

            app.activeDocument = target;
            const history = await hostControl.suspendHistory({
                documentID: targetId,
                name: "Paste from Winky"
            });
            let committed = false;
            try {
                const layer = await target.createLayer(constants.LayerKind.NORMAL, { name: "Winky · Photo" });
                await imaging.putPixels({
                    documentID: targetId,
                    layerID: layer.id,
                    imageData: pixels,
                    targetBounds: {
                        left: bounds.left + image.sourceBounds.left,
                        top: bounds.top + image.sourceBounds.top
                    }
                });
                await imaging.putLayerMask({
                    documentID: targetId,
                    layerID: layer.id,
                    imageData: maskData,
                    targetBounds: bounds,
                    replace: true
                });
                committed = true;
            } finally {
                await hostControl.resumeHistory(history, committed);
            }
        } finally {
            pixels?.dispose();
            maskData?.dispose();
            app.activeDocument = target;
        }
    }, { commandName: "Paste from Winky" });
}

let importing = false;

async function paste(getSource) {
    if (importing)
        return;
    if (!app.documents.length) {
        setStatus("Open a Photoshop document first.");
        return;
    }

    importing = true;
    const targetId = app.activeDocument.id;
    button.disabled = true;
    setStatus("Adding the photo and its mask…");
    try {
        await insertTransfer(targetId, await getSource());
        setStatus("Done: photo added with an editable layer mask.");
        return true;
    } catch (error) {
        console.error(error);
        setStatus(error?.message || "Couldn't import the photo.");
        return false;
    } finally {
        importing = false;
        button.disabled = false;
    }
}

button.addEventListener("click", () => paste(getTransfer));

let bridge;
let polling = false;
let timer;
let lastHeartbeat = 0;

async function findBridge() {
    const data = await storage.localFileSystem.getDataFolder();
    const nativePath = data.nativePath.replace(/\\/g, "/");
    const marker = nativePath.toLowerCase().lastIndexOf("/adobe/uxp/pluginsstorage/");
    if (marker < 0 || !/^[a-z]:\//i.test(nativePath))
        return null;
    // The plugin's data folder is under the same roaming AppData that Winky uses.
    const segments = nativePath.slice(0, marker).split("/");
    const drive = segments.shift();
    const roaming = [drive, ...segments.map(encodeURIComponent)].join("/");
    return storage.localFileSystem.getEntryWithUrl(`file:///${roaming}/Winky/PhotoshopShortcut/`);
}

async function pulseBridge() {
    if (polling)
        return;
    if (!app.documents.length) {
        setStatus("Open a document, then paste from Winky.", Boolean(bridge));
        return;
    }
    polling = true;
    try {
        if (!bridge) {
            bridge = await findBridge();
            if (!bridge)
                return;
            setStatus("Connected. After Copy for Photoshop, press Ctrl + V here.", true);
        }
        const now = Date.now();
        if (now - lastHeartbeat >= 1500) {
            const heartbeat = await bridge.createFile(readyFile, { overwrite: true });
            await heartbeat.write(String(now));
            lastHeartbeat = now;
        }

        if (importing)
            return;
        let request;
        try { request = await bridge.getEntry(requestFile); }
        catch (_) { return; }

        const claimedName = `claimed-${now}-${Math.random().toString(36).slice(2)}.txt`;
        try { await bridge.renameEntry(request, claimedName); }
        catch (_) { return; } // Another panel may have taken the request already.

        const claimed = await bridge.getEntry(claimedName);
        try {
            const text = await claimed.read();
            const first = text.indexOf("\n");
            const second = text.indexOf("\n", first + 1);
            const expiry = Number(text.slice(0, first));
            const id = text.slice(first + 1, second);
            if (first > 0 && second > first && /^[0-9a-f]{32}$/.test(id) && Number.isFinite(expiry) && expiry >= Date.now()) {
                const success = await paste(() => readTransfer(text.slice(second + 1)));
                const reply = await bridge.createFile(`ack-${id}.txt`, { overwrite: true });
                await reply.write(success ? "ok" : "error");
            }
        } finally {
            await claimed.delete();
        }
    } catch (_) {
        if (!bridge)
            setStatus("Start Winky and keep this panel open.", false);
        bridge = null;
        lastHeartbeat = 0;
    } finally {
        polling = false;
    }
}

function startShortcut() {
    if (timer)
        return;
    timer = setInterval(pulseBridge, 400);
    void pulseBridge();
}

function stopShortcut() {
    if (timer)
        clearInterval(timer);
    timer = undefined;
    lastHeartbeat = 0;
}

entrypoints.setup({
    panels: {
        winkyPanel: { show: startShortcut, hide: stopShortcut, destroy: stopShortcut }
    }
});
startShortcut();

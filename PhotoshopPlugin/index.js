const { app, action, constants, core, imaging } = require("photoshop");
const { storage, entrypoints } = require("uxp");

// Protocol shared with Winky: src/PhotoshopTransfer.cs, src/PhotoshopShortcut.cs and src/PhotoshopBridge.cs.
const clipboardHeader = "Winky Photoshop 2";
const transferPath = /^file:\/\/\/[a-z]:\/(?:[^/?#\r\n]+\/)*Winky\/Photoshop\/[0-9a-f]{32}\/$/i;
const readyFile = "ready-paste.txt";
const requestFile = "request-paste.txt";
const winkyFile = "winky-ready.txt";
const latestFile = "latest.json";
const previewFile = "latest-preview.png";
const maxPixels = 50000000;

const $ = id => document.getElementById(id);
const ui = {
    dot: $("dot"), connection: $("connection"), layer: $("layer"), remove: $("remove"),
    progress: $("progress"), fill: $("fill"), step: $("step"), cancel: $("cancel"),
    latest: $("latest"), empty: $("empty"), thumb: $("thumb"), latestName: $("latestName"),
    latestInfo: $("latestInfo"), add: $("add"), message: $("message")
};

let bridge = null;
let winkyRunning = false;
let busy = false;
let latest = null;
let latestStamp = 0;

// ---- Messages ----

function say(text, kind) {
    ui.message.textContent = text || "";
    ui.message.className = "message" + (kind ? " " + kind : "") + (text ? "" : " hidden");
}

function setProgress(value, text) {
    ui.progress.className = value === null ? "progress hidden" : "progress";
    if (value !== null)
        ui.fill.style.width = Math.round(value * 100) + "%";
    if (text)
        ui.step.textContent = text;
}

let lastUiState = null;

function refreshUi() {
    const dotClass = winkyRunning ? "dot on" : bridge ? "dot wait" : "dot";
    const connectionText = winkyRunning ? "Winky connected" : "Start Winky";

    const document = activeDocument();
    const layers = document ? document.activeLayers : [];
    const layerText = !document ? "No document open"
        : layers.length === 1 ? layers[0].name
        : layers.length === 0 ? "No layer selected" : `${layers.length} layers selected`;
    const removeDisabled = busy || !winkyRunning || !document || layers.length !== 1;
    const addDisabled = busy || !latest;

    if (lastUiState && lastUiState.dotClass === dotClass && lastUiState.connectionText === connectionText
        && lastUiState.layerText === layerText && lastUiState.removeDisabled === removeDisabled
        && lastUiState.addDisabled === addDisabled)
        return;
    lastUiState = { dotClass, connectionText, layerText, removeDisabled, addDisabled };

    ui.dot.className = dotClass;
    ui.connection.textContent = connectionText;
    ui.layer.textContent = layerText;
    ui.remove.disabled = removeDisabled;
    ui.add.disabled = addDisabled;
}

function activeDocument() {
    return app.documents.length ? app.activeDocument : null;
}

// ---- Transfers from Winky (photo + mask) ----

function getTransferUrl(text) {
    const lines = text.trim().split(/\r?\n/);
    if (lines.length !== 2 || lines[0] !== clipboardHeader || !transferPath.test(lines[1]))
        throw new Error("In Winky, click Copy for Photoshop on a Remove background result.");

    // The reference can come from the clipboard: accept only local transfers with the expected names.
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
        throw new Error("Incomplete mask. Try again from Winky.");
    const header = new DataView(buffer);
    const width = header.getUint32(0, true);
    const height = header.getUint32(4, true);
    const count = width * height;
    if (!width || !height || count > maxPixels || buffer.byteLength !== count + 8)
        throw new Error("Invalid mask. Try again from Winky.");
    return { width, height, pixels: new Uint8Array(buffer, 8, count) };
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
        throw new Error("This cutout is no longer available. Run Remove background again in Winky.");
    }
}

async function maskImage(mask) {
    return imaging.createImageDataFromBuffer(mask.pixels, {
        width: mask.width,
        height: mask.height,
        components: 1,
        chunky: false,
        colorSpace: "Grayscale",
        colorProfile: "Gray Gamma 2.2"
    });
}

// Adds the full photo as a new layer with an editable mask, centered. Without a document, opens one at the photo's size.
async function insertTransfer({ photo, mask }, layerName) {
    await core.executeAsModal(async ({ hostControl }) => {
        let target = activeDocument();
        if (!target)
            target = await app.documents.add({
                width: mask.width, height: mask.height, resolution: 72,
                mode: constants.NewDocumentMode.RGB, fill: constants.DocumentFill.TRANSPARENT,
                name: layerName.replace(/^Winky · /, "")
            });
        const targetId = target.id;

        const existingIds = new Set(Array.from(app.documents, document => document.id));
        const source = await app.open(photo);
        if (!existingIds.has(source.id))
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
            maskData = await maskImage(mask);

            app.activeDocument = target;
            const history = await hostControl.suspendHistory({ documentID: targetId, name: "Add from Winky" });
            let committed = false;
            try {
                const layer = await target.createLayer(constants.LayerKind.NORMAL, { name: layerName });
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
    }, { commandName: "Add from Winky" });
}

async function paste(getSource, layerName) {
    if (busy)
        return false;
    busy = true;
    refreshUi();
    say("Adding the photo and its mask…");
    try {
        await insertTransfer(await getSource(), layerName);
        say("Added: photo with an editable layer mask.", "done");
        return true;
    } catch (error) {
        console.error(error);
        say(error?.message || "Couldn't add the photo.", "error");
        return false;
    } finally {
        busy = false;
        refreshUi();
    }
}

ui.add.addEventListener("click", () => {
    if (latest)
        paste(() => readTransfer(clipboardHeader + "\n" + latest.transfer), "Winky · " + baseName(latest.name));
});

// ---- Remove background on the active layer ----

let job = null;

function findLayer(layers, id) {
    for (const layer of layers) {
        if (layer.id === id)
            return layer;
        if (layer.layers) {
            const found = findLayer(layer.layers, id);
            if (found)
                return found;
        }
    }
    return null;
}

function newId() {
    let id = "";
    for (let i = 0; i < 32; i++)
        id += Math.floor(Math.random() * 16).toString(16);
    return id;
}

const stepProgress = {
    "Reading the layer…": [0.18, "Sending the layer to Winky…"],
    "Finding the subject…": [0.4, "Finding the subject…"],
    "Refining edges…": [0.68, "Refining edges…"],
    "Saving photo with background removed…": [0.84, "Building the mask…"],
    "Building the mask…": [0.9, "Building the mask…"]
};

async function removeBackground() {
    if (busy || !bridge)
        return;
    const document = activeDocument();
    const layer = document?.activeLayers.length === 1 ? document.activeLayers[0] : null;
    if (!layer)
        return say("Select one layer first.", "error");
    if (layer.kind !== constants.LayerKind.NORMAL && layer.kind !== constants.LayerKind.SMARTOBJECT)
        return say("Select a pixel layer or a smart object.", "error");
    if (layer.allLocked || (layer.pixelsLocked && !layer.isBackgroundLayer))
        return say("Unlock the layer first.", "error");

    busy = true;
    const id = newId();
    const current = { id, documentId: document.id, layerId: layer.id, cancelled: false, started: Date.now() };
    job = current;
    say("");
    setProgress(0.04, "Reading the layer…");
    refreshUi();
    let staged = null;
    try {
        let size;
        await core.executeAsModal(async () => {
            const image = await imaging.getPixels({
                documentID: current.documentId,
                layerID: current.layerId,
                colorSpace: "RGB",
                colorProfile: "sRGB IEC61966-2.1",
                componentSize: 8,
                applyAlpha: false
            });
            try {
                if (current.cancelled || job !== current)
                    return;
                const { width, height, components } = image.imageData;
                if (width * height > maxPixels)
                    throw new Error("This layer is too large (over 50 MP).");
                const data = await image.imageData.getData({ chunky: true });
                if (current.cancelled || job !== current)
                    return;
                const buffer = new ArrayBuffer(16 + data.byteLength);
                const header = new DataView(buffer);
                "WKYR".split("").forEach((letter, i) => header.setUint8(i, letter.charCodeAt(0)));
                header.setUint32(4, width, true);
                header.setUint32(8, height, true);
                header.setUint32(12, components, true);
                new Uint8Array(buffer, 16).set(data);
                size = { width, height, left: image.sourceBounds.left, top: image.sourceBounds.top };
                staged = await bridge.createFile(`cutout-${id}.tmp`, { overwrite: true });
                await staged.write(buffer, { format: storage.formats.binary });
                if (current.cancelled || job !== current) {
                    try { await staged.delete(); } catch (_) { }
                    staged = null;
                    return;
                }
                await bridge.renameEntry(staged, `cutout-${id}.raw`);
                staged = null;
            } finally {
                image.imageData.dispose();
            }
        }, { commandName: "Read layer for Winky" });
        if (current.cancelled || job !== current) {
            try { await (await bridge.getEntry(`cutout-${id}.raw`)).delete(); } catch (_) { }
            if (job === current)
                finishJob("Cancelled.");
            return;
        }
        current.size = size;
        setProgress(0.12, "Sending the layer to Winky…");
    } catch (error) {
        console.error(error);
        if (staged) {
            try { await staged.delete(); } catch (_) { }
        }
        if (job === current)
            finishJob(current.cancelled ? "Cancelled."
                : /empty|bounds/i.test(String(error?.message)) ? "This layer is empty." : error?.message || "Couldn't read the layer.",
                current.cancelled ? undefined : "error");
    }
}

async function checkJob() {
    if (!job || !job.size || !bridge)
        return;
    const { id } = job;
    const entry = async name => { try { return await bridge.getEntry(name); } catch (_) { return null; } };

    const failure = await entry(`cutout-${id}.error`);
    if (failure) {
        let text = "";
        try { text = await failure.read(); } catch (_) { return; }
        try { await failure.delete(); } catch (_) { }
        return finishJob(job.cancelled ? "" : text || "Background removal failed.", "error");
    }
    const maskFile = await entry(`cutout-${id}.mask`);
    if (maskFile) {
        let buffer;
        try { buffer = await maskFile.read({ format: storage.formats.binary }); } catch (_) { return; }
        try { await maskFile.delete(); } catch (_) { }
        if (job.cancelled)
            return finishJob("");
        try {
            setProgress(0.96, "Adding the mask…");
            await applyMask(readMask(buffer));
            finishJob("Done: background hidden with a layer mask.", "done");
        } catch (error) {
            console.error(error);
            finishJob(error?.message || "Couldn't add the mask.", "error");
        }
        return;
    }

    const waiting = Date.now() - job.started;
    if (waiting > 180000) {
        try { await (await bridge.getEntry(`cutout-${id}.status`)).delete(); } catch (_) { }
        return finishJob("Winky is taking too long. Try again.", "error");
    }
    const status = await entry(`cutout-${id}.status`);
    if (status) {
        if (!winkyRunning && waiting > 10000) {
            try { await status.delete(); } catch (_) { }
            return finishJob("Winky stopped responding. Start Winky and try again.", "error");
        }
        if (!job.cancelled) {
            try {
                const text = (await status.read()).trim();
                const [value, label] = stepProgress[text] || [null, text];
                if (value !== null)
                    setProgress(value, label);
            } catch (_) { }
        }
        return;
    }
    // Not picked up: Winky is closed or busy with another job.
    if (await entry(`cutout-${id}.raw`) && waiting > 15000) {
        try { await (await bridge.getEntry(`cutout-${id}.raw`)).delete(); } catch (_) { }
        return finishJob("Winky didn't answer. Make sure it's running and try again.", "error");
    }
}

async function applyMask(mask) {
    const { documentId, layerId, size } = job;
    if (mask.width !== size.width || mask.height !== size.height)
        throw new Error("The mask doesn't match the layer. Try again.");
    await core.executeAsModal(async ({ hostControl }) => {
        const document = Array.from(app.documents).find(item => item.id === documentId);
        if (!document)
            throw new Error("The document was closed.");
        let layer = findLayer(document.layers, layerId);
        if (!layer)
            throw new Error("The layer was deleted.");
        app.activeDocument = document;
        const history = await hostControl.suspendHistory({ documentID: documentId, name: "Remove background (Winky)" });
        let committed = false;
        let maskData;
        try {
            if (layer.isBackgroundLayer) {
                // A background layer can't have a mask: turn it into a normal layer first, as Photoshop does.
                const beforeIds = new Set(Array.from(document.layers, item => item.id));
                await action.batchPlay([{
                    _obj: "set",
                    _target: [{ _ref: "layer", _property: "background" }],
                    to: { _obj: "layer", opacity: { _unit: "percentUnit", _value: 100 }, mode: { _enum: "blendMode", _value: "normal" } },
                    _options: { dialogOptions: "dontDisplay" }
                }], {});
                layer = Array.from(document.layers).find(item => !beforeIds.has(item.id))
                    || document.layers[document.layers.length - 1];
                if (!layer)
                    throw new Error("Could not convert the background layer.");
            }
            maskData = await maskImage(mask);
            await imaging.putLayerMask({
                documentID: documentId,
                layerID: layer.id,
                imageData: maskData,
                targetBounds: { left: size.left, top: size.top },
                replace: true
            });
            committed = true;
        } finally {
            maskData?.dispose();
            await hostControl.resumeHistory(history, committed);
        }
    }, { commandName: "Remove background (Winky)" });
}

function finishJob(text, kind) {
    job = null;
    busy = false;
    setProgress(null);
    say(text, kind);
    refreshUi();
}

ui.remove.addEventListener("click", removeBackground);
ui.cancel.addEventListener("click", async () => {
    if (!job)
        return;
    job.cancelled = true;
    try {
        await (await bridge.getEntry(`cutout-${job.id}.raw`)).delete();
        finishJob("Cancelled.");
    } catch (_) {
        setProgress(1, "Cancelling…"); // Already in Winky: its answer is thrown away when it arrives.
    }
});

// ---- Latest cutout from Winky ----

function baseName(name) {
    return String(name || "Photo").replace(/\.[^.]+$/, "");
}

function toBase64(bytes) {
    const table = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let out = "";
    for (let i = 0; i < bytes.length; i += 3) {
        const a = bytes[i], b = bytes[i + 1], c = bytes[i + 2];
        out += table[a >> 2] + table[((a & 3) << 4) | ((b ?? 0) >> 4)]
            + (b === undefined ? "=" : table[((b & 15) << 2) | ((c ?? 0) >> 6)])
            + (c === undefined ? "=" : table[c & 63]);
    }
    return out;
}

function ago(time) {
    const minutes = Math.round((Date.now() - time) / 60000);
    return minutes < 1 ? "just now" : minutes < 60 ? `${minutes} min ago` : `${Math.round(minutes / 60)} h ago`;
}

async function checkLatest() {
    let file;
    let stamp;
    try {
        file = await bridge.getEntry(latestFile);
        stamp = (await file.getMetadata()).dateModified.getTime();
    } catch (_) { return; }
    if (stamp !== latestStamp) {
        try {
            const data = JSON.parse(await file.read());
            if (!transferPath.test(data.transfer))
                return;
            let previewSrc = "";
            try {
                const preview = await (await bridge.getEntry(previewFile)).read({ format: storage.formats.binary });
                previewSrc = "data:image/png;base64," + toBase64(new Uint8Array(preview));
            } catch (_) { }
            latest = data;
            latestStamp = stamp;
            ui.latestName.textContent = baseName(data.name);
            ui.thumb.src = previewSrc;
            ui.latest.className = "";
            ui.empty.className = "empty hidden";
        } catch (error) { console.error(error); }
    }
    if (latest)
        ui.latestInfo.textContent = `${latest.width} × ${latest.height} px · ${ago(latest.time)}`;
}

// ---- Bridge with Winky (Ctrl + V after Copy for Photoshop, status, requests) ----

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

let polling = false;
let timer;
let lastHeartbeat = 0;
let lastCheck = 0;

async function pulse() {
    if (polling)
        return;
    polling = true;
    try {
        if (!bridge)
            bridge = await findBridge();
        if (!bridge)
            return;
        const now = Date.now();
        // Always announce the panel, even without an open document: Winky only arms Ctrl + V when it sees this.
        if (now - lastHeartbeat >= 1500) {
            const heartbeat = await bridge.createFile(readyFile, { overwrite: true });
            await heartbeat.write(String(now));
            lastHeartbeat = now;
        }
        if (now - lastCheck >= 1000) {
            lastCheck = now;
            try {
                const modified = (await (await bridge.getEntry(winkyFile)).getMetadata()).dateModified.getTime();
                winkyRunning = Math.abs(now - modified) < 6000;
            } catch (_) { winkyRunning = false; }
            await checkLatest();
        }
        await checkJob();
        await checkPasteRequest(now);
    } catch (error) {
        console.error(error);
        bridge = null;
        winkyRunning = false;
        lastHeartbeat = 0;
    } finally {
        polling = false;
        refreshUi();
    }
}

async function checkPasteRequest(now) {
    if (busy)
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
            const success = await paste(() => readTransfer(text.slice(second + 1)), "Winky · Photo");
            const reply = await bridge.createFile(`ack-${id}.txt`, { overwrite: true });
            await reply.write(success ? "ok" : "error");
        }
    } finally {
        await claimed.delete();
    }
}

function start() {
    if (timer)
        return;
    timer = setInterval(pulse, 400);
    void pulse();
}

function stop() {
    if (timer)
        clearInterval(timer);
    timer = undefined;
    lastHeartbeat = 0;
}

entrypoints.setup({
    panels: {
        winkyPanel: { show: start, hide: stop, destroy: stop }
    }
});
refreshUi();
start();

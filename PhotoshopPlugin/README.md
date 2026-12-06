# Winky for Photoshop

Brings a **Remove background** result from Winky into Photoshop as the full photo with an editable layer mask.

## Install

Double-click `Winky-Photoshop.ccx` in the Winky install folder (`%LOCALAPPDATA%\Programs\Winky`) and confirm in Creative Cloud. Then open **Plugins → Winky** in Photoshop 25.0 or later.

If you had the old **LucaUtils** plugin, remove it from Creative Cloud (Manage plugins): Winky 1.0 and later only talk to the Winky plugin.

## Use

1. Open a document in Photoshop and keep the **Plugins → Winky** panel open.
2. In Winky, run **Remove background** and click **Copy for Photoshop** on the result.
3. With the Photoshop document in front, press **Ctrl + V**. The plugin adds a centered layer with an editable mask. One Undo removes it.

The keyboard transfer works once and expires after 45 seconds. Ctrl + C in another program cancels it. The **Paste from Winky** button in the panel always works as a manual import.

The mask covers the whole photo, even if you exported the PNG with **Subject only**. The photo under the mask is normalized to PNG so its orientation is right. The plugin doesn't use the network: the local file permission is only used to open the photo and the mask from Winky's temp folder.

## Develop

1. Install **Adobe UXP Developer Tool** from Creative Cloud and turn on developer mode in Photoshop.
2. In UXP Developer Tool choose **Add Plugin**, pick `PhotoshopPlugin/manifest.json` and click **Load**.

`build-release.ps1` packs this folder into `Winky-Photoshop.ccx`. See [Adobe's guide to local installs](https://developer.adobe.com/uxp/guides/how-to/distribution/install/).

# Winky for Photoshop

A Photoshop panel that removes backgrounds with Winky, on your PC, and keeps the result editable as a layer mask.

## Install

The Winky setup installs the plugin when **Add the Photoshop plugin** is on (it is when Photoshop is found). Restart Photoshop, then open **Plugins → Winky**. Photoshop 25.0 or later.

To install by hand, double-click `Winky-Photoshop.ccx` in the Winky install folder (`%LOCALAPPDATA%\Programs\Winky`) and confirm in Creative Cloud.

## Use

The panel shows **Winky connected** while Winky is running.

- **Remove background**: select one pixel or smart object layer and click the button. Winky finds the subject and the plugin adds a layer mask to that same layer. Nothing is deleted: paint the mask to fix it, and one Undo removes it.
- **From Winky**: the last cutout made in Winky shows up here with a preview. **Add to document** places the full photo with its mask as a new layer. With no document open, it opens a new one at the photo's size.
- **Ctrl + V**: after **Copy for Photoshop** in Winky, press Ctrl + V in the document. It works once and expires after 45 seconds.

The mask always covers the whole photo, even if you exported the PNG with **Subject only**. The plugin doesn't use the network: it only reads and writes files in Winky's folders on your PC.

## Develop

1. Install **Adobe UXP Developer Tool** from Creative Cloud and turn on developer mode in Photoshop.
2. In UXP Developer Tool choose **Add Plugin**, pick `PhotoshopPlugin/manifest.json` and click **Load**.

`build-release.ps1` packs this folder into `Winky-Photoshop.ccx`. See [Adobe's guide to local installs](https://developer.adobe.com/uxp/guides/how-to/distribution/install/).

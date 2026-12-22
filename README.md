# ShareFrame

Share just a portion of your screen in Teams, Zoom, Discord, Meet or anything else that can
share a window.

ShareFrame puts a resizable, see-through frame on your screen. Whatever is inside the frame is
mirrored into a second window, and that window is what you pick in your meeting app. The frame
itself and its label are never shared.

## Download

Grab `ShareFrame.exe` from the [latest release](../../releases/latest). It is a single
self-contained file: no installer and no .NET runtime needed. Windows may show a SmartScreen
prompt the first time because the exe is not code-signed.

Requirements: 64-bit Windows 10 version 2004 or later, or Windows 11.

## Use

1. Run `ShareFrame.exe`. An orange frame appears.
2. Drag the label to move the frame; drag any edge or corner to resize it. The inside of the
   frame is a real hole, so you can click and type through it.
3. In your meeting app choose to share a *window* and pick
   **Region Share (share this window)**.
4. Right-click the label for size presets, a toggle for showing your mouse cursor, and Exit.

Drag the frame against the top of a monitor, or resize its top edge up to it, and the label
flips to the bottom edge of the frame so the shared area reaches the very top row of the screen.
Pull the frame back down to flip the label back to the top.

## How it works

- The frame is a topmost window whose interior is cut out of its window region. It is marked
  `WDA_EXCLUDEFROMCAPTURE`, so it never appears in any capture.
- The monitor under the frame is captured with Windows.Graphics.Capture. Each frame is cropped
  with a GPU-to-GPU copy straight into a Direct3D 11 flip-model swap chain on the mirror
  window. Nothing is read back to the CPU, and it only redraws when the screen changes.
- The Direct3D device is created on the GPU that drives the monitor being captured, so frames
  do not cross adapters on multi-GPU machines.
- The mirror window sits at the bottom of the Z-order and is almost fully transparent on screen
  (window capture still sees it at full opacity). Do not minimise it, or the share freezes.

On Windows 10 the system draws a yellow border around the captured monitor; Windows 11 does not.

## Build

Needs the .NET 10 SDK on Windows.

```
dotnet publish -c Release -o dist
```

This produces `dist/ShareFrame.exe`. Pushing a tag such as `v1.0.0` makes CI build the exe and
attach it to a GitHub release.

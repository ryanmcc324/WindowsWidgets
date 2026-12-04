# FolderPop

Small app folders for the Windows taskbar. Click the folder's icon and a flyout slides up next
to it with your apps in a grid. Click an app to launch it. This keeps shortcuts off your desktop.

## Make a folder

1. **Double-click `bin\FolderPop.exe`.** A new, empty folder opens, with its name ready to type.
   Type a name (e.g. *Games*) and press Enter.
2. **Drag icons onto it.** Desktop shortcuts, Start-menu apps, `.exe` files, documents and
   folders all work. The folder stays open while you drag, and its icons wiggle like iPhone edit mode.
3. Click **Done**.
4. A shortcut for the folder is now on your desktop. Right-click it and choose
   **Pin to taskbar**, then delete the desktop copy.

Shortcut: dragging icons straight onto `FolderPop.exe` makes a new folder that already holds them.

You can make as many folders as you like. Each one gets its own taskbar spot.

### What happens to what you drag in

| You drag in | What FolderPop does |
|---|---|
| A shortcut from your desktop | **Moves** it in, so it leaves your desktop |
| A shortcut from anywhere else (e.g. Start menu) | Copies it |
| An app (`.exe`), file or folder | Makes a shortcut to it. The real thing is never moved. |

## Change a folder later

- Right-click the open flyout and choose **Edit folder**. You can also drag icons onto the
  folder's desktop shortcut.
- In edit mode, click a tile's **–** badge to remove it. Removed items go to the Recycle Bin, so
  they can be restored.
- Click the name at the top to rename the folder. The pinned taskbar icon keeps working.

The taskbar icon's mini-grid updates itself after changes. Windows caches taskbar icons, so if
it looks stale, right-click the flyout and choose **Refresh taskbar icon**. If that doesn't do
it, unpin and pin it again.

## Using the flyout

| Do this | What happens |
|---|---|
| Click an app | Launches it |
| Click anywhere else, or press Esc | Closes the flyout |
| Drag sideways, scroll the wheel, or press ← → | Switches pages (more than 9 apps) |
| Right-click the panel | Edit folder / Open in File Explorer / Refresh taskbar icon |

The flyout follows Windows' light or dark app setting.

## Resource use

Nothing runs in the background. The flyout is a short-lived process: it starts when you click
the icon and exits as soon as it closes. While it's closed it uses no memory and no CPU.
While it's open it sits at 0% CPU and about 95 MB of memory, which is the baseline for the
WPF framework it's built on. It opens in about 0.4 s.

## Where things live

- Folders: `Folders\` next to `bin\`. Each one is a normal Windows folder of shortcuts.
- Generated icons: `%LOCALAPPDATA%\FolderPop\icons`.

## Rebuild

Edit `src\FolderPop.cs`, then run:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses the C# compiler that comes with Windows, so nothing needs installing.

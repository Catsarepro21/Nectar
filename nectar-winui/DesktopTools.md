# Desktop tools

Open **Nectar Files**, **File Basket**, **Sort Downloads**, **Park Window** or **Shortcut Conflicts** from Spotlight. The Dock utility menu also opens Desktop tools.

## Files and the basket

- In Spotlight, search for a file and right-click a result to collect it or open radial actions. The Files tab also accepts a folder selection and supports filtering. It shows the first 100 matches.
- Hold a file over a folder or a breadcrumb for 620 ms to navigate in Nectar Files. Dropping there copies files. It leaves originals in place and stops if a filename already exists. A multi-file copy can finish partially.
- Drop files on the basket or click file names in Files. Drag **Drag all** into an app that accepts file drops, or use **Copy files**. The receiving app controls attachment support. Basket paths stay in memory for this session.
- In Files use **Paste PNG** or Ctrl+V outside text fields to name and save a clipboard bitmap. Existing files are never overwritten.

## Explorer

In **Keys**, turn on Explorer integration to add **Nectar file actions** for files and folders and **Paste screenshot here with Nectar** on folder backgrounds. Look under **Show more options** on Windows 11. The commands call your current Nectar executable. Disable this option before moving or removing the executable. Turn it back on in the new location. This uses per-user registrations and does not replace the system menu. Use local paths. The commands do not support network shares.

## Download review

**Sort** checks up to 150 recent files in the Windows Downloads folder. It reads the origin host from local zone metadata when available. Check individual proposals before choosing **Move selected**. Ambiguous files can stay where they are. Undo is available through this session, subject to name conflicts and changed files.

## Park a window

With the app active, invoke Spotlight and choose **Park Window**. Choose a phrase the title or completion notification will actually contain. If using notifications, check the sender display name and grant Windows notification access. A phrase match is a hint, not a guarantee the job succeeded. A minimized window is checked every two seconds while parked. Restore it manually to cancel or use **Restore all**. Apps that report no such signal need manual restoration.

## Keys

Enable **Ctrl+Alt+F8** here, then hold the chord to magnify a still view of the area around the cursor. Drag to draw arrows and release the chord to dismiss. Escape also dismisses. Gaming Mode suppresses the shortcut. Capture stays in memory.

Paste or import simple, unquoted CSV with one binding per line. The first field is an executable name or a wildcard. For example

```csv
code.exe,Ctrl+Alt+C,Copy reference
*,Alt+Shift+N,New item
```

Switch to the app with Keys open. Matching imported shortcuts appear in the panel. Save locally to persist the list. This does not discover app shortcuts automatically or change them.

using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Nectar.WinUI.Services;

public sealed record ClipboardEntry(
    string Id,
    string Kind,
    string PreviewText,
    string FullContent,
    bool IsPinned,
    DateTimeOffset CapturedAt);

public sealed class ClipboardHistoryService
{
    private const int MaxEntries = 15;
    private readonly List<ClipboardEntry> _entries = [];
    private string _lastCapturedSignature = string.Empty;

    public IReadOnlyList<ClipboardEntry> Entries => _entries;
    public event EventHandler? HistoryChanged;

    public void Initialize()
    {
        try
        {
            Clipboard.ContentChanged += OnClipboardContentChanged;
        }
        catch
        {
            // Headless / restricted environments may disallow Clipboard listener
        }
    }

    private async void OnClipboardContentChanged(object? sender, object e)
    {
        await CaptureCurrentAsync();
    }

    public async Task CaptureCurrentAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view is null) return;

            string? kind = null;
            string? full = null;

            if (view.Contains(StandardDataFormats.Text))
            {
                string txt = (await view.GetTextAsync()).Trim();
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    kind = Uri.TryCreate(txt, UriKind.Absolute, out _) ? "Link" : "Text";
                    full = txt;
                }
            }
            else if (view.Contains(StandardDataFormats.WebLink))
            {
                var uri = await view.GetWebLinkAsync();
                if (uri is not null)
                {
                    kind = "Link";
                    full = uri.ToString();
                }
            }
            else if (view.Contains(StandardDataFormats.StorageItems))
            {
                var items = await view.GetStorageItemsAsync();
                var paths = items.OfType<IStorageItem>().Select(i => i.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                if (paths.Count > 0)
                {
                    kind = "File";
                    full = string.Join("\n", paths);
                }
            }

            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(full)) return;
            string sig = $"{kind}:{full}";
            if (sig == _lastCapturedSignature) return;
            _lastCapturedSignature = sig;

            string preview = full.Replace("\r", " ").Replace("\n", " ");
            if (preview.Length > 84) preview = preview[..81] + "...";

            var existingPinned = _entries.FirstOrDefault(x => x.FullContent == full && x.IsPinned);
            _entries.RemoveAll(x => x.FullContent == full && !x.IsPinned);
            if (existingPinned is null)
            {
                _entries.Insert(0, new ClipboardEntry(Guid.NewGuid().ToString("N"), kind, preview, full, false, DateTimeOffset.Now));
            }

            TrimToLimit();
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public void CopyBack(ClipboardEntry entry)
    {
        try
        {
            var pkg = new DataPackage();
            if (entry.Kind == "Link" && Uri.TryCreate(entry.FullContent, UriKind.Absolute, out var uri))
            {
                pkg.SetWebLink(uri);
                pkg.SetText(entry.FullContent);
            }
            else
            {
                pkg.SetText(entry.FullContent);
            }
            _lastCapturedSignature = $"{entry.Kind}:{entry.FullContent}";
            Clipboard.SetContent(pkg);
        }
        catch { }
    }

    public void TogglePin(string id)
    {
        int idx = _entries.FindIndex(e => e.Id == id);
        if (idx < 0) return;
        var item = _entries[idx];
        _entries[idx] = item with { IsPinned = !item.IsPinned };
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearUnpinned()
    {
        _entries.RemoveAll(e => !e.IsPinned);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TrimToLimit()
    {
        var pinned = _entries.Where(e => e.IsPinned).ToList();
        var unpinned = _entries.Where(e => !e.IsPinned).Take(Math.Max(0, MaxEntries - pinned.Count)).ToList();
        _entries.Clear();
        _entries.AddRange(pinned);
        _entries.AddRange(unpinned);
    }
}

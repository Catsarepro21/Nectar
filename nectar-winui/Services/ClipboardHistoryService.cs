using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Nectar.WinUI.Services;

public sealed record ClipboardEntry(
    string Id,
    string Kind,
    string PreviewText,
    string FullContent,
    bool IsPinned,
    DateTimeOffset CapturedAt);

public sealed class ClipboardHistoryService : IDisposable
{
    private const int MaxEntries = 15;
    private const string ExcludeFromMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";

    private readonly object _sync = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly List<ClipboardEntry> _entries = [];
    private string _lastCapturedSignature = string.Empty;
    private bool _subscribed;

    public IReadOnlyList<ClipboardEntry> Entries
    {
        get { lock (_sync) return [.. _entries]; }
    }

    public static IReadOnlyList<ClipboardEntry> Filter(IReadOnlyList<ClipboardEntry> entries, string? rawQuery)
    {
        if (entries is null || entries.Count == 0) return Array.Empty<ClipboardEntry>();
        if (string.IsNullOrWhiteSpace(rawQuery)) return entries;
        return entries
            .Where(e => CommandPaletteEngine.MatchesClipboardQuery(e.PreviewText, e.FullContent, e.Kind, e.IsPinned, rawQuery))
            .ToList();
    }

    public event EventHandler? HistoryChanged;

    public void Initialize()
    {
        try
        {
            if (_subscribed) return;
            Clipboard.ContentChanged += OnClipboardContentChanged;
            _subscribed = true;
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
        if (!await _captureGate.WaitAsync(0)) return;
        try
        {
            var view = Clipboard.GetContent();
            if (view is null) return;

            // Respect password-manager / OS privacy markers so secrets are never captured (fail-closed)
            if (view.Contains(ExcludeFromMonitorFormat)) return;
            if (view.Contains(CanIncludeInHistoryFormat))
            {
                try
                {
                    object? flag = await view.GetDataAsync(CanIncludeInHistoryFormat);
                    if (flag is int i && i == 0) return;
                    if (flag is uint u && u == 0) return;
                    if (flag is bool b && !b) return;
                    if (flag is byte[] bytes && bytes.Length >= 4 && BitConverter.ToUInt32(bytes, 0) == 0) return;
                    if (flag is IRandomAccessStream ras)
                    {
                        using (ras)
                        using (var reader = new DataReader(ras.GetInputStreamAt(0)))
                        {
                            uint loaded = await reader.LoadAsync(4);
                            if (loaded < 4) return;
                            reader.ByteOrder = ByteOrder.LittleEndian;
                            if (reader.ReadUInt32() == 0) return;
                        }
                    }
                    else if (flag is IInputStream input)
                    {
                        using (var reader = new DataReader(input))
                        {
                            uint loaded = await reader.LoadAsync(4);
                            if (loaded < 4) return;
                            reader.ByteOrder = ByteOrder.LittleEndian;
                            if (reader.ReadUInt32() == 0) return;
                        }
                    }
                }
                catch
                {
                    // Fail closed if a password manager attached the marker but reading it threw
                    return;
                }
            }

            string? kind = null;
            string? full = null;

            if (view.Contains(StandardDataFormats.Text))
            {
                string txt = (await view.GetTextAsync()).Trim();
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    bool isWebUrl = Uri.TryCreate(txt, UriKind.Absolute, out var parsedUri)
                                    && (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps);
                    kind = isWebUrl ? "Link" : "Text";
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

            lock (_sync)
            {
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

                TrimToLimitLocked();
            }

            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
        finally
        {
            _captureGate.Release();
        }
    }

    public void CopyBack(ClipboardEntry entry)
    {
        try
        {
            var pkg = new DataPackage();
            if (entry.Kind == "Link" && Uri.TryCreate(entry.FullContent, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                pkg.SetWebLink(uri);
                pkg.SetText(entry.FullContent);
            }
            else
            {
                pkg.SetText(entry.FullContent);
            }
            lock (_sync)
            {
                _lastCapturedSignature = $"{entry.Kind}:{entry.FullContent}";
            }
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }
        catch { }
    }

    public void TogglePin(string id)
    {
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => e.Id == id);
            if (idx < 0) return;
            var item = _entries[idx];
            _entries[idx] = item with { IsPinned = !item.IsPinned };
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearUnpinned()
    {
        lock (_sync)
        {
            _entries.RemoveAll(e => !e.IsPinned);
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TrimToLimitLocked()
    {
        var pinned = _entries.Where(e => e.IsPinned).ToList();
        var unpinned = _entries.Where(e => !e.IsPinned).Take(Math.Max(0, MaxEntries - pinned.Count)).ToList();
        _entries.Clear();
        _entries.AddRange(pinned);
        _entries.AddRange(unpinned);
    }

    public void Dispose()
    {
        if (!_subscribed) return;
        try
        {
            Clipboard.ContentChanged -= OnClipboardContentChanged;
        }
        catch { }
        _subscribed = false;
    }
}

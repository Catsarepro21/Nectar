using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Nectar.WinUI.Services;

public sealed record ClipboardEntry(
    string Id,
    string Kind,
    string PreviewText,
    string FullContent,
    bool IsPinned,
    DateTimeOffset CapturedAt,
    byte[]? ImageBytes = null);

public sealed class ClipboardHistoryService : IDisposable
{
    private const int MaxEntries = 15;
    private const string ExcludeFromMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";

    private readonly object _sync = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly List<ClipboardEntry> _entries = [];
    private readonly Queue<ClipboardEntry> _pasteStack = new();
    private string _lastCapturedSignature = string.Empty;
    private bool _subscribed;
    private volatile bool _isRecordingPaused;
    private volatile bool _isPasteStackActive;
    private volatile bool _cleanCopyUrlScrubEnabled = true;
    private uint _lastSelfWriteSequence;

    public bool IsRecordingPaused => _isRecordingPaused;
    public bool IsPasteStackActive => _isPasteStackActive;
    public bool CleanCopyUrlScrubEnabled
    {
        get => _cleanCopyUrlScrubEnabled;
        set => _cleanCopyUrlScrubEnabled = value;
    }

    public event EventHandler<string>? CleanCopyUrlScrubbed;
    public event Action<byte[]>? BitmapCaptured;
    public int PasteStackCount { get { lock (_sync) return _pasteStack.Count; } }

    public event EventHandler? PasteStackChanged;

    public void SetRecordingPaused(bool paused)
    {
        _isRecordingPaused = paused;
        PasteStackChanged?.Invoke(this, EventArgs.Empty);
    }

    public void StartPasteStack()
    {
        lock (_sync)
        {
            _pasteStack.Clear();
            _isPasteStackActive = true;
        }
        PasteStackChanged?.Invoke(this, EventArgs.Empty);
    }

    public void StopPasteStack()
    {
        lock (_sync)
        {
            _pasteStack.Clear();
            _isPasteStackActive = false;
        }
        PasteStackChanged?.Invoke(this, EventArgs.Empty);
    }

    public ClipboardEntry? PopNextPasteStackItem()
    {
        ClipboardEntry? next = null;
        lock (_sync)
        {
            if (_pasteStack.Count > 0)
            {
                next = _pasteStack.Dequeue();
                if (_pasteStack.Count == 0) _isPasteStackActive = false;
            }
        }
        if (next is not null) PasteStackChanged?.Invoke(this, EventArgs.Empty);
        return next;
    }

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
        if (_isRecordingPaused) return;
        if (!await _captureGate.WaitAsync(0)) return;
        try
        {
            var view = Clipboard.GetContent();
            if (view is null) return;

            if (!await MayCaptureAsync(view)) return;

            string? kind = null;
            string? full = null;
            byte[]? capturedImageBytes = null;

            if (view.Contains(StandardDataFormats.Text))
            {
                string txt = await view.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    string trimmedForUrl = txt.Trim();
                    bool isSingleLine = !txt.Contains('\n') && !txt.Contains('\r');
                    bool isWebUrl = isSingleLine
                                    && Uri.TryCreate(trimmedForUrl, UriKind.Absolute, out var parsedUri)
                                    && (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps);
                    kind = isWebUrl ? "Link" : "Text";
                    full = txt;

                    if (isWebUrl && _cleanCopyUrlScrubEnabled)
                    {
                        uint seq = SafeGetClipboardSequenceNumber();
                        if (seq == 0 || seq != _lastSelfWriteSequence)
                        {
                            string cleaned = SmartLensEngine.StripTrackingParameters(trimmedForUrl);
                            if (!string.Equals(cleaned, trimmedForUrl, StringComparison.Ordinal))
                            {
                                full = cleaned;
                                try
                                {
                                    var cleanPkg = new DataPackage();
                                    cleanPkg.SetText(cleaned);
                                    if (Uri.TryCreate(cleaned, UriKind.Absolute, out var cleanUri))
                                    {
                                        cleanPkg.SetWebLink(cleanUri);
                                    }
                                    Clipboard.SetContent(cleanPkg);
                                    Clipboard.Flush();
                                    _lastSelfWriteSequence = SafeGetClipboardSequenceNumber();
                                    CleanCopyUrlScrubbed?.Invoke(this, cleaned);
                                }
                                catch { }
                            }
                        }
                    }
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
            else if (view.Contains(StandardDataFormats.Bitmap))
            {
                var bmpRef = await view.GetBitmapAsync();
                if (bmpRef is not null)
                {
                    using var stream = await bmpRef.OpenReadAsync();
                    if (stream.Size > 0 && stream.Size <= 4 * 1024 * 1024)
                    {
                        using var reader = new DataReader(stream);
                        uint size = (uint)stream.Size;
                        await reader.LoadAsync(size);
                        var bytes = new byte[size];
                        reader.ReadBytes(bytes);
                        kind = "Image";
                        full = $"image:{bytes.Length}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16]}";
                        capturedImageBytes = bytes;
                    }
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

                string preview = kind == "Image" && capturedImageBytes is not null
                    ? $"Screenshot / Image ({Math.Max(1, capturedImageBytes.Length / 1024)} KB)"
                    : full.Replace("\r", " ").Replace("\n", " ");
                if (preview.Length > 84) preview = preview[..81] + "...";

                var existingPinned = _entries.FirstOrDefault(x => x.FullContent == full && x.IsPinned);
                _entries.RemoveAll(x => x.FullContent == full && !x.IsPinned);
                var created = existingPinned ?? new ClipboardEntry(Guid.NewGuid().ToString("N"), kind, preview, full, false, DateTimeOffset.Now, capturedImageBytes);
                if (existingPinned is null)
                {
                    _entries.Insert(0, created);
                }
                if (_isPasteStackActive)
                {
                    _pasteStack.Enqueue(created);
                }

                TrimToLimitLocked();
            }

            HistoryChanged?.Invoke(this, EventArgs.Empty);
            if (kind == "Image" && capturedImageBytes is { Length: > 0 })
            {
                BitmapCaptured?.Invoke(capturedImageBytes);
            }
        }
        catch { }
        finally
        {
            _captureGate.Release();
        }
    }

    internal static async Task<bool> MayCaptureAsync(DataPackageView view)
    {
        try
        {
            if (view.Contains(ExcludeFromMonitorFormat) || view.Contains("Clipboard Viewer Ignore")) return false;
            foreach (string key in new[] { CanIncludeInHistoryFormat, "CanUploadToCloudClipboard" })
            {
                if (!view.Contains(key)) continue;
                object? flag = await view.GetDataAsync(key);
                if (flag is IInputStream || flag is IRandomAccessStream)
                {
                    using var input = flag is IRandomAccessStream random ? random.GetInputStreamAt(0) : (IInputStream)flag;
                    using var reader = new DataReader(input) { ByteOrder = ByteOrder.LittleEndian };
                    if (await reader.LoadAsync(4) != 4 || reader.ReadUInt32() != 1) return false;
                }
                else if (!ReliabilityHelpers.ClipboardMarkerAllows(flag)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    public async Task<bool> CopyBackAsync(ClipboardEntry entry)
    {
        try
        {
            var pkg = new DataPackage();
            if (entry.Kind == "Image" && entry.ImageBytes is { Length: > 0 })
            {
                var ras = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(entry.ImageBytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(ras));
            }
            else if (entry.Kind == "Link" && Uri.TryCreate(entry.FullContent, UriKind.Absolute, out var uri)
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
            return true;
        }
        catch { return false; }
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

    public async Task<(bool Ok, string Message)> StripFormattingToPlainTextAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view is null || !view.Contains(StandardDataFormats.Text))
            {
                return (false, "No text on clipboard to strip");
            }
            string plain = await view.GetTextAsync();
            if (string.IsNullOrEmpty(plain))
            {
                return (false, "Clipboard text is empty");
            }
            var pkg = new DataPackage();
            pkg.SetText(plain);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            _lastSelfWriteSequence = SafeGetClipboardSequenceNumber();
            return (true, $"Stripped formatting ({plain.Length} chars ready as plain text)");
        }
        catch (Exception ex)
        {
            return (false, $"Could not strip clipboard formatting: {ex.Message}");
        }
    }

    /// <summary>
    /// Materializes a clipboard bitmap stream (BMP/DIB/PNG/etc.) into a bounded temp PNG under
    /// %TEMP%\NectarDrop\snip_yyyyMMdd_HHmmss.png so Win+Shift+S snips can be dragged straight out.
    /// </summary>
    public static async Task<string?> MaterializeBitmapToTempPngAsync(byte[] imageBytes, DateTimeOffset? now = null)
    {
        if (imageBytes is null || imageBytes.Length == 0 || imageBytes.Length > 12 * 1024 * 1024)
            return null;

        try
        {
            string dropDir = Path.Combine(Path.GetTempPath(), "NectarDrop");
            Directory.CreateDirectory(dropDir);
            string stamp = (now ?? DateTimeOffset.Now).ToString("yyyyMMdd_HHmmss");
            string targetPath = Path.Combine(dropDir, $"snip_{stamp}.png");
            if (File.Exists(targetPath))
            {
                targetPath = Path.Combine(dropDir, $"snip_{stamp}_{Environment.TickCount64 % 1000:D3}.png");
            }

            // Fast-path if clipboard bytes are already a PNG
            bool isAlreadyPng = imageBytes.Length >= 8
                && imageBytes[0] == 0x89 && imageBytes[1] == 0x50 && imageBytes[2] == 0x4E && imageBytes[3] == 0x47
                && imageBytes[4] == 0x0D && imageBytes[5] == 0x0A && imageBytes[6] == 0x1A && imageBytes[7] == 0x0A;

            if (isAlreadyPng)
            {
                await File.WriteAllBytesAsync(targetPath, imageBytes);
            }
            else
            {
                using var inputRas = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(inputRas.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(imageBytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                inputRas.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(inputRas);
                var softwareBitmap = await decoder.GetSoftwareBitmapAsync();
                using (softwareBitmap)
                using (var outRas = new InMemoryRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outRas);
                    encoder.SetSoftwareBitmap(softwareBitmap);
                    await encoder.FlushAsync();

                    outRas.Seek(0);
                    uint outSize = (uint)outRas.Size;
                    if (outSize == 0) return null;
                    var pngBytes = new byte[outSize];
                    using var reader = new DataReader(outRas.GetInputStreamAt(0));
                    await reader.LoadAsync(outSize);
                    reader.ReadBytes(pngBytes);
                    await File.WriteAllBytesAsync(targetPath, pngBytes);
                }
            }

            RecentFileCatcherService.PruneOldTempSnips(dropDir, maxFiles: 24);
            return File.Exists(targetPath) ? targetPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static uint SafeGetClipboardSequenceNumber()
    {
        try { return OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0; }
        catch { return 0; }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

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

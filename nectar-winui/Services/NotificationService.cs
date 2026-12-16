using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Nectar.WinUI.Services;

public sealed record ToastItem(uint Id, string AppName, string Title, string Body, DateTimeOffset CreationTime);

public sealed class NotificationService
{
    private UserNotificationListener? _listener;

    public bool IsSupported { get; private set; }
    public string StatusMessage { get; private set; } = "Checking notification access...";
    public IReadOnlyList<ToastItem> Items { get; private set; } = [];

    public event EventHandler? NotificationsChanged;

    public async Task InitializeAsync()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access == UserNotificationListenerAccessStatus.Allowed)
            {
                IsSupported = true;
                StatusMessage = "Connected to Windows notifications";
                _listener.NotificationChanged += (_, _) => _ = RefreshAsync();
                await RefreshAsync();
            }
            else
            {
                IsSupported = false;
                StatusMessage = "Notification access restricted (requires Windows notification permission or packaged identity).";
                NotificationsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            IsSupported = false;
            StatusMessage = "Windows notification feed unavailable in unpackaged mode.";
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task RefreshAsync()
    {
        if (_listener is null || !IsSupported) return;
        try
        {
            var raw = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var list = new List<ToastItem>();
            foreach (var n in raw.OrderByDescending(x => x.CreationTime).Take(6))
            {
                string appName = n.AppInfo?.DisplayInfo?.DisplayName ?? "Windows";
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var texts = binding?.GetTextElements()?.Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? [];
                string title = texts.Count > 0 ? texts[0] : appName;
                string body = texts.Count > 1 ? string.Join(" ", texts.Skip(1)) : string.Empty;
                list.Add(new ToastItem(n.Id, appName, title, body, n.CreationTime));
            }
            Items = list;
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }
}

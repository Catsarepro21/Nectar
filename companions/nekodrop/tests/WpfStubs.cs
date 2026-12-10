// SPDX-License-Identifier: GPL-2.0-only
// Minimal compile-time stubs so App.NectarBridge.cs can be unit-tested cross-platform without WPF.
namespace System.Windows.Threading
{
    public enum DispatcherPriority { Normal }

    public sealed class Dispatcher
    {
        public Task BeginInvoke(Delegate method) => Task.CompletedTask;
        public DispatcherOperation<T> InvokeAsync<T>(Func<T> callback, DispatcherPriority priority, CancellationToken ct) =>
            new(Task.FromResult(callback()));
    }

    public sealed class DispatcherOperation<T>(Task<T> task)
    {
        public Task<T> Task { get; } = task;
    }
}

namespace System.Windows
{
    public enum MessageBoxButton { YesNo, OK }
    public enum MessageBoxImage { Question, Warning }
    public enum MessageBoxResult { No, Yes, OK }

    public static class MessageBox
    {
        public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
            MessageBoxResult.No;
    }
}

namespace Microsoft.Win32
{
    public sealed class OpenFileDialog
    {
        public bool Multiselect { get; set; }
        public bool CheckFileExists { get; set; }
        public string Title { get; set; } = "";
        public string[] FileNames { get; } = Array.Empty<string>();
        public bool? ShowDialog() => false;
    }
}

namespace NekoDrop
{
    public sealed class DeviceEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Model { get; set; } = "";
        public string Protocol { get; set; } = "";
        public bool ForAsk { get; set; }
        public bool Stale { get; set; }
        public bool Busy { get; set; }
        public string State { get; set; } = "";
        public double Progress { get; set; }
    }

    public sealed class AppModel
    {
        public string Air { get; set; } = "ready";
        public bool Looking { get; set; }
        public List<DeviceEntry> Devices { get; } = new();
        public List<object> Requests { get; } = new();
    }

    public sealed partial class App
    {
        private string[] _startArgs = Array.Empty<string>();
        private bool _quitting;
        private System.Windows.Threading.Dispatcher Dispatcher { get; } = new();
        private AppModel Model { get; } = new();

        private void Quit() { _quitting = true; }
        private void ShowSendWindow() { }
        private void ShowWindow() { }
        private void SendFilesTo(DeviceEntry[] targets, string[] paths) { }
    }
}

using System.ComponentModel;
using System.Reflection;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Raises the events of a <see cref="FileSystemWatcher"/> as the runtime does, without reaching a real limit.
/// </summary>
internal static class WatcherErrors
{
    /// <summary>
    /// What Linux reports for a folder that gets no inotify watch. On macOS a plain <see cref="IOException"/> means lost
    /// changes, so the tests raise another error there that ends the watching.
    /// </summary>
    public static IOException WatchLimit()
    {
        const string message = "The configured user limit (65536) on the number of inotify watches has been reached.";
        return OperatingSystem.IsMacOS() ? new DirectoryNotFoundException(message) : new IOException(message);
    }

    public static InternalBufferOverflowException Overflow() => new("Too many changes at once.");

    public static void Raise(FileSystemWatcher watcher, Exception error) =>
        Raise(watcher, "OnError", new ErrorEventArgs(error));

    /// <summary>Reports a saved file, which reaches nobody once the watcher is disposed.</summary>
    public static void RaiseChanged(FileSystemWatcher watcher, string path) =>
        Raise(watcher, "OnChanged", new FileSystemEventArgs(
            WatcherChangeTypes.Changed, Path.GetDirectoryName(path)!, Path.GetFileName(path)));

    private static void Raise(FileSystemWatcher watcher, string method, EventArgs args) =>
        typeof(FileSystemWatcher)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [args]);

    /// <summary>
    /// Holds the events of a watcher back until <see cref="Deliver"/>, as when the runtime has raised one that the
    /// handler has not received yet. Disposing the watcher does not take such an event back.
    /// </summary>
    public sealed class Delayed : ISynchronizeInvoke
    {
        private readonly List<(Delegate Handler, object?[]? Args)> _events = [];

        public int Count => _events.Count;

        public bool InvokeRequired => true;

        public IAsyncResult BeginInvoke(Delegate method, object?[]? args)
        {
            _events.Add((method, args));
            return Task.CompletedTask;
        }

        public void Deliver()
        {
            foreach (var (handler, args) in _events)
                handler.DynamicInvoke(args);
        }

        public object? EndInvoke(IAsyncResult result) => throw new NotSupportedException();

        public object? Invoke(Delegate method, object?[]? args) => throw new NotSupportedException();
    }
}

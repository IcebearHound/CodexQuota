using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace Quota.Desktop;

// A slot and a wake signal share the existing per-profile single-instance namespace.
internal sealed class NotificationWake(string name) : IDisposable
{
    private readonly MemoryMappedFile slot = MemoryMappedFile.CreateOrOpen(name + ".Slot", 17);
    private readonly Mutex access = new(false, name + ".Lock");
    internal EventWaitHandle Signal { get; } = new(false, EventResetMode.AutoReset, name);

    internal void Send(Guid id)
    {
        Enter();
        try
        {
            using var view = slot.CreateViewAccessor();
            view.WriteArray(1, id.ToByteArray(), 0, 16);
            view.Write(0, true);
            Signal.Set();
        }
        finally { access.ReleaseMutex(); }
    }

    internal Guid? Take()
    {
        Enter();
        try
        {
            using var view = slot.CreateViewAccessor();
            if (!view.ReadBoolean(0)) return null;
            var bytes = new byte[16];
            view.ReadArray(1, bytes, 0, bytes.Length);
            view.Write(0, false);
            return new Guid(bytes);
        }
        finally { access.ReleaseMutex(); }
    }

    private void Enter()
    {
        try { access.WaitOne(); }
        catch (AbandonedMutexException) { }
    }

    public void Dispose() { Signal.Dispose(); access.Dispose(); slot.Dispose(); }
}

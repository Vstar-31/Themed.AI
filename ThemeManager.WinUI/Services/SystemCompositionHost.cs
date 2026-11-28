using System.Runtime.InteropServices;

namespace ThemeManager.WinUI.Services;

/// <summary>
/// Owns the one Windows.System dispatcher queue controller and the one Windows.UI.Composition compositor that every
/// widget and atmosphere window uses for its transparent system backdrop. Both must outlive every window.
/// Before this class, the first window to need a queue kept its controller in an instance field, so closing that
/// window could shut the queue down underneath every other open window, and each window created (and never
/// released) a compositor of its own. UI thread only.
/// </summary>
internal static class SystemCompositionHost
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        [In, Out, MarshalAs(UnmanagedType.IUnknown)] ref object? controller);

    // Held for the whole process on purpose: releasing the controller shuts the thread's queue down.
    private static object? _controller;
    private static Windows.UI.Composition.Compositor? _compositor;

    public static Windows.UI.Composition.Compositor GetCompositor()
    {
        if (_compositor is not null) return _compositor;

        if (Windows.System.DispatcherQueue.GetForCurrentThread() is null)
        {
            var options = new DispatcherQueueOptions
            {
                Size = Marshal.SizeOf<DispatcherQueueOptions>(),
                ThreadType = 2,    // DQTYPE_THREAD_CURRENT
                ApartmentType = 2, // DQTAT_COM_STA
            };
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, ref _controller));
        }

        _compositor = new Windows.UI.Composition.Compositor();
        return _compositor;
    }
}

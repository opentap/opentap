using System;

namespace OpenTap
{
    /// <summary>Provides context-local application shutdown notifications.</summary>
    public static class ApplicationContext
    {
        static int disposing;

        /// <summary>Raised once when this hosted instance is disposed, before cooperative thread cancellation.
        /// Handlers run synchronously on the disposing thread, cannot cancel disposal, and should not block indefinitely.
        /// Exceptions are reported without preventing other handlers or engine shutdown. Not raised for ordinary process exit.</summary>
        public static event EventHandler Disposing;

        // Engine services that must remain available during Disposing (notably logging)
        // release their resources in the final phase.
        internal static event EventHandler Disposed;

        internal static void DisposeInstance()
        {
            if (System.Threading.Interlocked.Exchange(ref disposing, 1) != 0) return;
            var handlers = Disposing;
            Disposing = null;
            Notify(handlers);
            try { TapThread.Shutdown(); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            handlers = Disposed;
            Disposed = null;
            Notify(handlers);
        }

        static void Notify(EventHandler handlers)
        {
            if (handlers == null) return;
            foreach (EventHandler handler in handlers.GetInvocationList())
            {
                try { handler(null, EventArgs.Empty); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
        }

    }
}

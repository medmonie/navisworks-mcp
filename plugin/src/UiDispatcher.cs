using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace NavisworksMcp
{
    /// <summary>
    /// Marshals work from the bridge's socket threads onto the Navisworks UI thread.
    ///
    /// Design notes:
    ///  * The Navisworks API is single-threaded (STA). Every API call goes through Invoke().
    ///  * We use BeginInvoke + wait-with-timeout, never Control.Invoke: Control.Invoke cannot be cancelled
    ///    and would hang a socket thread forever if the UI is stuck.
    ///  * A modal dialog runs a nested message loop that still pumps our posted callbacks. Executing API
    ///    calls inside someone else's modal loop is re-entrant and unsafe, so every work item checks
    ///    whether the main window is disabled (the Win32 signature of an open modal) and refuses.
    ///  * If a work item times out before it starts, it is marked abandoned and becomes a no-op when the
    ///    UI thread eventually gets to it - so a timed-out "hide items" never fires later by surprise.
    /// </summary>
    internal static class UiDispatcher
    {
        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        private static Control _marshal;
        private static int _uiThreadId;
        private static int _executing;   // UI thread only: > 0 while a request's handler is running
        private static IntPtr _mainHwnd = IntPtr.Zero;

        public static bool IsReady
        {
            get { return _marshal != null && _marshal.IsHandleCreated && !_marshal.IsDisposed; }
        }

        /// <summary>Must be called on the Navisworks UI thread (plugin OnLoaded / Execute).</summary>
        public static void InitializeOnUiThread()
        {
            if (IsReady) return;
            _uiThreadId = Thread.CurrentThread.ManagedThreadId;
            var c = new Control();
            c.CreateControl();
            var forceHandle = c.Handle; // BeginInvoke needs a real window handle
            if (forceHandle == IntPtr.Zero) throw new InvalidOperationException("Could not create UI marshalling window.");
            _marshal = c;
            ResolveMainWindow();
        }

        private static IntPtr ResolveMainWindow()
        {
            if (_mainHwnd != IntPtr.Zero && IsWindow(_mainHwnd)) return _mainHwnd;
            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    p.Refresh();
                    _mainHwnd = p.MainWindowHandle;
                }
            }
            catch
            {
                _mainHwnd = IntPtr.Zero;
            }
            return _mainHwnd;
        }

        /// <summary>Thread-safe check (pure Win32): is a modal dialog disabling the Navisworks main window?</summary>
        public static bool IsModalDialogOpen()
        {
            var h = ResolveMainWindow();
            return h != IntPtr.Zero && !IsWindowEnabled(h);
        }

        private static bool IsModalDialogOpenOnUiThread()
        {
            if (IsModalDialogOpen()) return true;
            foreach (Form f in System.Windows.Forms.Application.OpenForms)
            {
                if (f != null && f.Visible && f.Modal) return true;
            }
            return false;
        }

        public static T Invoke<T>(Func<T> work, int timeoutMs, bool allowWhenModal = false)
        {
            if (!IsReady)
                throw new RpcException("BRIDGE_NOT_READY", "The UI dispatcher is not initialised.",
                    "Restart the bridge from Add-ins > MCP Bridge, or restart Navisworks.");

            if (Thread.CurrentThread.ManagedThreadId == _uiThreadId)
                return work();

            var item = new WorkItem<T>(work, allowWhenModal);
            try
            {
                _marshal.BeginInvoke(new MethodInvoker(item.Run));
            }
            catch (Exception ex)
            {
                item.Done.Dispose();
                throw new RpcException("BRIDGE_NOT_READY", "Could not post work to the Navisworks UI thread: " + ex.Message,
                    "Navisworks may be shutting down.");
            }

            if (!item.Done.Wait(timeoutMs))
            {
                if (item.TryAbandon())
                {
                    item.Done.Dispose();   // Run will see Abandoned and never touch Done
                    if (IsModalDialogOpen())
                        throw new RpcException("MODAL_DIALOG_OPEN",
                            "A modal dialog is open in Navisworks, so the request was not executed.",
                            "Ask the user to close the open dialog in Navisworks, then retry.");
                    throw new RpcException("UI_THREAD_TIMEOUT",
                        "Navisworks did not pick up the request within " + timeoutMs + " ms; it was cancelled and NOT executed.",
                        "Navisworks is busy (loading, rendering, running a clash test). Wait and retry, or raise uiTimeoutMs in config.json.");
                }
                item.Release();   // Run disposes Done when it finishes
                throw new RpcException("OPERATION_STILL_RUNNING",
                    "The request started inside Navisworks but did not finish within " + timeoutMs + " ms.",
                    "It is still running in Navisworks. Do not repeat it; check state with get_session_status / get_clash_tests in a while.");
            }

            item.Release();
            if (item.Error != null)
            {
                var rpc = item.Error as RpcException;
                if (rpc != null) throw rpc;
                throw new UiWorkException(item.Error);
            }
            return item.Result;
        }

        private sealed class WorkItem<T>
        {
            private const int Pending = 0, Running = 1, Abandoned = 2;
            private readonly Func<T> _fn;
            private readonly bool _allowWhenModal;
            private int _state = Pending;

            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            private int _released;   // the caller and Run each call Release once; the second one disposes (audit L10)

            public void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) == 1) Done.Dispose();
            }
            public T Result;
            public Exception Error;

            public WorkItem(Func<T> fn, bool allowWhenModal)
            {
                _fn = fn;
                _allowWhenModal = allowWhenModal;
            }

            public bool TryAbandon()
            {
                return Interlocked.CompareExchange(ref _state, Abandoned, Pending) == Pending;
            }

            public void Run()
            {
                if (Interlocked.CompareExchange(ref _state, Running, Pending) != Pending) return;
                try
                {
                    if (!_allowWhenModal && IsModalDialogOpenOnUiThread())
                        throw new RpcException("MODAL_DIALOG_OPEN",
                            "A modal dialog is open in Navisworks, so the request was not executed.",
                            "Ask the user to close the open dialog in Navisworks, then retry.");
                    // A long API call (clash run, save, load) may pump the message loop, and a queued request would
                    // then start INSIDE the running one. The Navisworks API is not re-entrant: refuse instead.
                    if (_executing > 0)
                        throw new RpcException("NAVISWORKS_BUSY",
                            "Navisworks is still executing an earlier request, so this one was not executed.",
                            "Wait for the earlier call to finish, then retry. Nothing was changed by this call.");
                    _executing++;
                    try { Result = _fn(); }
                    finally { _executing--; }
                }
                catch (Exception ex)
                {
                    Error = ex;
                }
                finally
                {
                    Done.Set();
                    Release();
                }
            }
        }
    }

    /// <summary>Wraps a non-RPC exception thrown on the UI thread, preserving the original.</summary>
    internal sealed class UiWorkException : Exception
    {
        public UiWorkException(Exception inner) : base(inner.Message, inner) { }
    }
}

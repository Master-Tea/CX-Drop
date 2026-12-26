using System;
using System.Threading;
using Windows.Networking.Sockets;

namespace CX_Drop.Nearby
{
    // On Mobile a radio or socket can already be closed by the OS when a
    // timeout, suspend or navigation callback tries to release it. In particular,
    // exceptions from CancelAfter callbacks escape on a thread-pool thread.
    internal static class TransferCleanup
    {
        internal static void Try(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Transfer cleanup: " + ex.Message); }
        }

        internal static CancellationTokenRegistration CloseOnCancel(this CancellationToken token, IDisposable socket)
            => token.Register(() => Try(socket.Dispose));

        // The listener can be stopped after the event is queued but before
        // the callback obtains the accepted socket from WinRT.
        internal static StreamSocket AcceptedSocket(StreamSocketListenerConnectionReceivedEventArgs args)
        {
            try { return args.Socket; }
            catch (Exception) { return null; }
        }
    }
}

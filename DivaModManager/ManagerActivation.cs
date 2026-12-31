using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    // One writer per portable installation. Link activations go to the existing
    // UI so they share its install lock and never create a second config writer.
    internal sealed class ManagerActivation : IDisposable
    {
        private const int Limit = 16384;
        private readonly string name;
        private readonly Mutex lifetime;
        private readonly CancellationTokenSource shutdown = new();
        internal bool IsPrimary { get; }

        internal ManagerActivation(string executable)
        {
            var path = Path.GetFullPath(executable).ToUpperInvariant();
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24];
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            name = $"DivaModManager-{process.SessionId}-{key}";
            lifetime = new Mutex(false, @"Local\" + name, out bool created);
            IsPrimary = created;
        }

        internal static bool Accepts(string link)
        {
            if (link == "") return true; // Bring the current window to the front.
            try
            {
                ModTransferPage.ParseProtocol(link);
                return true;
            }
            catch (InvalidDataException) { return false; }
        }

        internal async Task ForwardAsync(string link)
        {
            if (!Accepts(link))
                throw new InvalidDataException("一键安装链接格式无效。");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            var data = Encoding.UTF8.GetBytes(link);
            var size = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
            await pipe.WriteAsync(size, limit.Token).ConfigureAwait(false);
            await pipe.WriteAsync(data, limit.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(size.AsMemory(0, 1), limit.Token).ConfigureAwait(false);
            if (size[0] != 1)
                throw new InvalidDataException("管理器未接收安装请求。");
        }

        internal async Task ListenAsync(Action<string> receive)
        {
            var token = shutdown.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(4));
                    var size = new byte[4];
                    await pipe.ReadExactlyAsync(size, limit.Token).ConfigureAwait(false);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(size);
                    if (length is < 0 or > Limit)
                        continue;
                    var bytes = new byte[length];
                    await pipe.ReadExactlyAsync(bytes, limit.Token).ConfigureAwait(false);
                    string link = Encoding.UTF8.GetString(bytes);
                    if (!Accepts(link))
                        continue;
                    receive(link);
                    await pipe.WriteAsync(new byte[] { 1 }, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (token.IsCancellationRequested)
                        return;
                    Global.logger?.WriteLine($"无法接收一键安装请求。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                    await Task.Delay(800).ConfigureAwait(false);
                }
            }
        }

        public void Dispose()
        {
            shutdown.Cancel();
            shutdown.Dispose();
            lifetime.Dispose();
        }
    }
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LobbyService.LocalServer
{
    public class MessageReader : IDisposable
    {
        public event Action<Message> OnMessage;
        public event Action OnDisconnected;
        
        private CancellationTokenSource _tokenSource;
        private StreamReader _reader;
        private int _started;
        private volatile bool _disposed;
        
        
        /// <param name="reader">The stream to read newline delimited messages from.</param>
        /// <param name="autoStart">If false, call <see cref="Start"/> once handlers are subscribed.</param>
        public MessageReader(StreamReader reader, bool autoStart = true)
        {
            _tokenSource = new CancellationTokenSource();
            _reader = reader;
            if (autoStart) Start();
        }

        /// <summary>
        /// Starts the receive loop. Calling more than once has no effect.
        /// </summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            _ = ReceiveLoopAsync(_reader);
        }
        
        public async Task<Message> WaitForMessageAsync(Guid messageId, float timeoutSeconds, CancellationToken token)
        {
            if (_disposed) return Message.CreateFailure(Error.Cancelled, messageId);
            
            var combined = CancellationTokenSource.CreateLinkedTokenSource(token, _tokenSource.Token);
            var tcs = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Listener(Message msg)
            {
                if (msg.RequestId != messageId) return;
                
                OnMessage -= Listener;
                tcs.TrySetResult(msg);
            }

            OnMessage += Listener;

            try
            {
                var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), combined.Token);
                var completed = await Task.WhenAny(tcs.Task, delayTask);

                if (completed == tcs.Task) return await tcs.Task;

                OnMessage -= Listener;
                return null;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception e)
            {
                SharedLogger.WriteLine(e);
                throw;
            }
            finally { OnMessage -= Listener; }
        }
        
        private async Task ReceiveLoopAsync(StreamReader reader)
        {
            try
            {
                while (!_tokenSource.IsCancellationRequested)
                {
                    string line;
                    try
                    {
                        line = await reader.ReadLineAsync().AsCancellable(_tokenSource.Token);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (IOException) { break; }
                    catch (ObjectDisposedException) { break; }

                    if (line == null) break;

                    if (!MessageSerializer.Deserialize(line, out var message))
                    {
                        SharedLogger.WriteLine($"Received badly formatted message: {Environment.NewLine}{line}.");
                        continue;
                    }

                    try
                    {
                        OnMessage?.Invoke(message);
                    }
                    catch (Exception e)
                    {
                        // A failing handler must not end the loop, otherwise the connection would
                        // silently stop being read and OnDisconnected would never be raised.
                        SharedLogger.WriteLine(e);
                    }
                }
            }
            catch (Exception e)
            {
                SharedLogger.WriteLine(e);
            }
            finally
            {
                try { OnDisconnected?.Invoke(); }
                catch (Exception e) { SharedLogger.WriteLine(e); }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _tokenSource?.Cancel();
            _tokenSource?.Dispose();
        }
    }
}
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Shubbak.Ipc;

/// <summary>
/// Named-pipe server for CLI and bar clients.
/// </summary>
/// <remarks>
/// <para>
/// A named pipe rather than a TCP socket: it is faster for local traffic, it needs
/// no port, and Windows secures it with an ACL so another user on the same machine
/// cannot drive your window manager.
/// </para>
/// <para>
/// Each client gets its own connection and its own reader task. Requests are
/// handed to the caller through <see cref="RequestHandler"/>, which the daemon
/// marshals onto its single thread - the tree must never be touched from a pipe
/// thread, or an arrange pass could observe a half-mutated tree.
/// </para>
/// </remarks>
public sealed class IpcServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<ClientConnection> _clients = [];
    private volatile ClientConnection[] _publishedClients = [];
    private readonly Lock _gate = new();

    private Task? _acceptLoop;
    private bool _disposed;

    /// <summary>
    /// Which pipe to bind.
    /// </summary>
    /// <remarks>
    /// Only ever set by tests, and by the companions' shared pump on their behalf. The
    /// name is fixed per account, so a test server binding it would either collide with
    /// a running window manager or, worse, have its clients quietly connect to that one
    /// instead - which presents as every assertion timing out for no visible reason. An
    /// isolated name lets the IPC tests run on a desktop that is using Shubbak at the
    /// time.
    /// </remarks>
    public string PipeName { get; init; } = IpcProtocol.PipeName;

    /// <summary>
    /// Reports something worth knowing, without this assembly knowing how to log.
    /// </summary>
    /// <remarks>
    /// This layer deliberately has no dependencies, so it cannot reach the logger -
    /// but refusing a connection or a subscription in silence is exactly the failure
    /// mode being fixed elsewhere. The host wires this to its own logging.
    /// </remarks>
    public Action<string>? Warn { get; set; }

    /// <summary>
    /// Handles one request, returning the response.
    /// </summary>
    /// <remarks>
    /// Invoked from a pipe thread. Implementations must marshal any work that
    /// touches window manager state onto the daemon thread.
    /// </remarks>
    public delegate Task<IpcResponse> RequestHandler(IpcRequest request);

    /// <summary>
    /// Handles one request, knowing which connection it came over.
    /// </summary>
    /// <remarks>
    /// The extra argument exists for two things a plain handler cannot do: say who asked
    /// - the pid behind the pipe, for a report - and tie something to the connection's
    /// lifetime, which is what a leased context is. Everything else is the same as
    /// <see cref="RequestHandler"/>.
    /// </remarks>
    public delegate Task<IpcResponse> ClientAwareRequestHandler(IpcRequest request, IpcClientInfo client);

    private ClientAwareRequestHandler? _handler;

    /// <summary>
    /// Raised when a client's connection has ended, with its id, once per connection.
    /// </summary>
    /// <remarks>
    /// From a pipe thread, like the handler. What a host does with it - releasing the
    /// leases the connection held - is the host's business; this layer knows only that
    /// the connection is gone.
    /// </remarks>
    public Action<long>? ClientDisconnected { get; set; }

    /// <summary>
    /// Raised when the handler threw for a request, with the method it was handling.
    /// </summary>
    /// <remarks>
    /// The request is still answered - with the failure, so the client is not left to
    /// time out - and the connection stays. This is for the host to log it: the server
    /// has no logger of its own, on purpose, and a failure that reached neither the
    /// client nor the log was how a handler bug went undiagnosed.
    /// </remarks>
    public Action<string, Exception>? HandlerFaulted { get; set; }

    /// <summary>Starts listening.</summary>
    public void Start(RequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        Start((request, _) => handler(request));
    }

    /// <summary>Starts listening, telling the handler which connection each request came over.</summary>
    public void Start(ClientAwareRequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _handler = handler;

        // Several listeners run concurrently. With only one, there is a window
        // between accepting a client and creating the next instance during which
        // nothing is listening - so back-to-back CLI invocations fail
        // intermittently, which is maddening to diagnose because it is timing
        // dependent and never reproduces under a debugger.
        //
        // Each loop's first pipe instance is created here, on the caller's thread,
        // before the loop is started. Created inside the loop instead, Start returned
        // with nothing yet listening, and a client that connected in the next few
        // milliseconds - a test, a script that starts the daemon and then talks to it -
        // found no pipe and was told the server was not running. The pipe exists, and
        // IsServerRunning answers true, from the moment Start returns.
        _acceptLoop = Task.WhenAll(
            Enumerable.Range(0, ListenerCount).Select(_ =>
            {
                NamedPipeServerStream first = CreatePipe();
                return Task.Run(() => AcceptLoopAsync(first));
            }));
    }

    private NamedPipeServerStream CreatePipe() => new(
        PipeName,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// How many pipe instances listen at once.
    /// </summary>
    /// <remarks>
    /// Four is ample: the CLI is one short-lived client at a time, and the bar holds
    /// one long-lived connection per monitor.
    /// </remarks>
    private const int ListenerCount = 4;

    /// <summary>How many clients are connected.</summary>
    public int ClientCount
    {
        get { lock (_gate) return _clients.Count; }
    }

    /// <summary>
    /// Pushes an event to every client subscribed to its topic.
    /// </summary>
    /// <remarks>
    /// Fire-and-forget. A bar that stops reading must never be able to block the
    /// window manager, so a client whose buffer has filled is disconnected rather
    /// than waited on.
    /// </remarks>
    public void Publish(string topic, string json)
    {
        ClientConnection[] clients = _publishedClients;

        if (clients.Length == 0) return;

        string message = JsonSerializer.Serialize(
            new IpcEvent(topic, json), IpcJsonContext.Default.IpcEvent);

        foreach (ClientConnection client in clients)
            if (client.IsSubscribed(topic)) client.TryEnqueue(message);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream? first)
    {
        while (!_shutdown.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;

            try
            {
                // The instance Start made, the first time round; a fresh one after.
                pipe = first ?? CreatePipe();
                first = null;

                await pipe.WaitForConnectionAsync(_shutdown.Token).ConfigureAwait(false);

                // Bounded. Every connected client costs a lock taken on the daemon
                // thread for every event published, so an unbounded set is a way for
                // one runaway process to slow the window manager down for everybody.
                var client = new ClientConnection(pipe, this);
                bool room;
                lock (_gate)
                {
                    // The four listeners must reserve/add under the same lock.
                    room = _clients.Count < IpcProtocol.MaxClients;
                    if (room)
                    {
                        _clients.Add(client);
                        _publishedClients = [.. _clients];
                    }
                }

                if (!room)
                {
                    Warn?.Invoke(
                        $"refusing a connection: already serving {IpcProtocol.MaxClients} clients");

                    pipe.Dispose();
                    pipe = null;
                    continue;
                }

                _ = client.RunAsync(_shutdown.Token);
                pipe = null;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                // A client that vanished mid-handshake is entirely routine.
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    /// <summary>
    /// Whether anything would receive an event on this topic.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Exists to be asked <i>before</i> the payload is built. <see cref="Publish"/>
    /// takes the serialised body as an argument, so the caller has already paid for it
    /// by the time the client list is checked - and it was being paid on every event
    /// whether or not anybody was connected, and whether or not anybody who was
    /// connected had asked for that topic.
    /// </para>
    /// <para>
    /// Measured on the daemon thread, that made publishing the largest single
    /// allocator: a p99 of about 64 KB per call, ahead of the layout pass. A workspace
    /// switch emits a dozen events.
    /// </para>
    /// <para>
    /// Kept as a count per topic rather than recomputed by walking the clients,
    /// because walking them needs the lock this is meant to avoid taking. The counts
    /// move only when a client subscribes or leaves, which is rare; this is read on
    /// every event, which is not.
    /// </para>
    /// </remarks>
    public bool HasSubscribers(string topic)
    {
        lock (_gate) return _subscribedToAll > 0 || _topicSubscribers.ContainsKey(topic);
    }

    /// <summary>
    /// How many clients are subscribed to each topic, by name, and how many asked
    /// for everything; a snapshot, for the diagnostic report.
    /// </summary>
    /// <remarks>
    /// The question this answers is "who is listening": a palette key that does
    /// nothing is a <c>signal</c> with no subscriber, and a bar that should not be
    /// paying for a topic is one that appears here when it should not. Read from the
    /// same counts <see cref="HasSubscribers"/> reads, so the two cannot disagree.
    /// </remarks>
    public (IReadOnlyDictionary<string, int> ByTopic, int ToEverything) SubscriberCounts()
    {
        lock (_gate)
            return (new Dictionary<string, int>(_topicSubscribers, StringComparer.Ordinal), _subscribedToAll);
    }

    /// <summary>
    /// The pipe handles of every client subscribed to a topic.
    /// </summary>
    /// <remarks>
    /// Handles rather than process ids, because resolving one to the other is a Win32
    /// call and this assembly has no Win32 in it - the protocol and its transport are
    /// deliberately portable. The caller resolves them; see
    /// <c>Win32Foreground.ProcessIdOfPipeClient</c>.
    /// </remarks>
    public IReadOnlyList<nint> SubscriberPipeHandles(string topic)
    {
        ClientConnection[] clients;
        lock (_gate) clients = [.. _clients];

        List<nint> handles = [];

        foreach (ClientConnection client in clients)
        {
            if (!client.IsSubscribed(topic)) continue;

            nint handle = client.PipeHandle;
            if (handle != 0) handles.Add(handle);
        }

        return handles;
    }

    /// <summary>How many clients asked for every topic.</summary>
    private int _subscribedToAll;

    /// <summary>How many clients asked for each named topic.</summary>
    /// <remarks>
    /// A count, not a set. Two bars subscribing to the same topic and one of them
    /// leaving must not take the topic with it, which is what removal from a set
    /// would do.
    /// </remarks>
    private readonly Dictionary<string, int> _topicSubscribers = new(StringComparer.Ordinal);

    /// <summary>Called under <see cref="_gate"/> when a client takes a subscription.</summary>
    private void AddSubscriber(string topic)
    {
        _topicSubscribers[topic] = _topicSubscribers.GetValueOrDefault(topic) + 1;
    }

    /// <summary>Called when a client goes away, so its interest goes with it.</summary>
    private void ForgetSubscriptions(ClientConnection client)
    {
        (bool all, string[] topics) = client.TakeSubscriptions();

        lock (_gate)
        {
            if (all && _subscribedToAll > 0) _subscribedToAll--;

            foreach (string topic in topics)
            {
                if (!_topicSubscribers.TryGetValue(topic, out int count)) continue;

                if (count <= 1) _topicSubscribers.Remove(topic);
                else _topicSubscribers[topic] = count - 1;
            }
        }
    }

    private void Remove(ClientConnection client)
    {
        // Before the list, so a topic cannot be left registered to a client that has
        // gone - which would keep the payload being built for a bar that closed hours
        // ago, silently undoing the saving this exists for.
        ForgetSubscriptions(client);

        bool removed;
        lock (_gate)
        {
            removed = _clients.Remove(client);
            if (removed) _publishedClients = [.. _clients];
        }

        // Once, however many paths noticed the disconnect: the read loop finishing and
        // disposal both arrive here, and a lease released twice is a lease released
        // for a connection that may since have been reused.
        if (removed) ClientDisconnected?.Invoke(client.Id);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        ClientConnection[] clients;
        lock (_gate) clients = [.. _clients];

        // Before cancelling, not after. Publishing only queues a message onto each
        // client's outbox for its writer to send, so tearing the pipes down first
        // discarded whatever had not gone yet - and the last thing published is the
        // one that matters most, because it is the notice that the window manager is
        // leaving. A bar that misses it sits there attached to nothing.
        await FlushClientsAsync(clients).ConfigureAwait(false);

        await _shutdown.CancelAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _clients.Clear();
            _publishedClients = [];
        }

        foreach (ClientConnection client in clients) client.Dispose();

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _shutdown.Dispose();
    }

    /// <summary>
    /// Gives every client's writer a bounded moment to send what it already has.
    /// </summary>
    /// <remarks>
    /// Bounded, and that is the whole design. A client that has stopped reading must
    /// never be able to hold the window manager open - which is the same property the
    /// outbox has, where a backlog is dropped rather than waited on. A quarter of a
    /// second is far more than the few milliseconds a healthy client needs and far
    /// less than anyone would notice on the way out.
    /// </remarks>
    private static async Task FlushClientsAsync(ClientConnection[] clients)
    {
        if (clients.Length == 0) return;

        foreach (ClientConnection client in clients) client.Wake();

        long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 4);

        while (Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(10).ConfigureAwait(false);

            // The outbox empties when the writer takes the batch, which is a moment
            // before it writes it - so emptiness is nearly, not quite, delivery. The
            // delay above is taken first so there is always one tick after the last
            // batch is claimed for it to reach the pipe.
            if (!Array.Exists(clients, client => client.HasPending)) return;
        }
    }

    /// <summary>One connected client.</summary>
    private sealed class ClientConnection : IDisposable
    {
        private static long s_nextId;

        private readonly NamedPipeServerStream _pipe;
        private readonly IpcServer _server;
        private readonly HashSet<string> _subscriptions = new(StringComparer.Ordinal);
        private Queue<string> _outbox = new();
        private Queue<string> _sending = new();
        private readonly Lock _gate = new();

        private bool _subscribedToAll;
        private bool _streaming; // Accessed only by the connection loop, after an accepted handshake.
        private bool _disposed;

        public ClientConnection(NamedPipeServerStream pipe, IpcServer server)
        {
            _pipe = pipe;
            _server = server;
            Id = Interlocked.Increment(ref s_nextId);
        }

        /// <summary>
        /// This connection, distinct from every other the server has had.
        /// </summary>
        /// <remarks>
        /// A counter rather than the pipe handle, because handles are reused by the
        /// operating system the moment one closes - and the point of an id is to name a
        /// connection that has gone.
        /// </remarks>
        public long Id { get; }

        /// <summary>This connection as the handler sees it.</summary>
        public IpcClientInfo Info => new(Id, PipeHandle);

        /// <summary>
        /// Whether this client has fallen behind and needs to re-read the world.
        /// </summary>
        /// <remarks>
        /// Set when the outbox overflows, cleared once the notice has been sent.
        /// </remarks>
        private bool _needsResync;

        public bool IsSubscribed(string topic)
        {
            lock (_gate) return _subscribedToAll || _subscriptions.Contains(topic);
        }

        /// <summary>The handle of this client's end of the pipe, or zero.</summary>
        /// <remarks>
        /// Exposed so the daemon can ask Windows which process is on the other side.
        /// The server itself has no use for it and deliberately does not interpret it.
        /// </remarks>
        public nint PipeHandle
        {
            get
            {
                try
                {
                    return _pipe.IsConnected ? _pipe.SafePipeHandle.DangerousGetHandle() : 0;
                }
                catch (ObjectDisposedException)
                {
                    // Disconnected between the check and the read. Nothing to grant
                    // rights to, and nothing worth reporting.
                    return 0;
                }
            }
        }

        /// <summary>
        /// Reports and clears what this client was subscribed to.
        /// </summary>
        /// <remarks>
        /// Cleared as it is read so the server's counts cannot be decremented twice by
        /// a disconnect that is noticed from two places at once - the read loop
        /// finishing and disposal both reach <c>Remove</c>.
        /// </remarks>
        public (bool All, string[] Topics) TakeSubscriptions()
        {
            lock (_gate)
            {
                bool all = _subscribedToAll;
                string[] topics = [.. _subscriptions];

                _subscribedToAll = false;
                _subscriptions.Clear();

                return (all, topics);
            }
        }

        public void TryEnqueue(string message)
        {
            bool wake;
            lock (_gate)
            {
                wake = _outbox.Count == 0 && !_needsResync;
                // Bounded, because the window manager must never be held hostage by a
                // stalled bar.
                //
                // Dropping the backlog was already right; doing it silently was not. A
                // client mirroring state has no way to notice that events went missing,
                // so it carries on displaying whatever it last heard about, wrong and
                // confident, until something unrelated happens to correct it. The
                // resync notice below turns that into something self-healing: the
                // client is told its picture is stale and re-reads it.
                if (_outbox.Count >= MaxQueuedEvents)
                {
                    _outbox.Clear();
                    _needsResync = true;
                    return;
                }

                _outbox.Enqueue(message);
            }

            // Signal the empty -> nonempty transition. One token per event left
            // hundreds of empty writer iterations after flushing a single burst.
            if (wake) _pending.Release();
        }

        /// <summary>How many pushed events may wait before the backlog is dropped.</summary>
        private const int MaxQueuedEvents = 512;

        /// <summary>Released whenever there is something to flush.</summary>
        /// <remarks>
        /// The loop used to race the reader against a sixteen-millisecond timer, so
        /// every connected client woke sixty times a second forever on an idle desktop
        /// and the losing timer was abandoned rather than cancelled. Waiting on a
        /// signal costs nothing until there is something to send.
        /// </remarks>
        private readonly SemaphoreSlim _pending = new(0);

        /// <summary>Whether anything is still queued to send.</summary>
        public bool HasPending
        {
            get { lock (_gate) return _outbox.Count > 0 || _needsResync; }
        }

        /// <summary>Asks the writer to send what it has, without queueing anything new.</summary>
        /// <remarks>
        /// For shutdown. The writer waits on this signal rather than polling, so the
        /// only way to make it look at a queue it is not expecting is to signal it.
        /// </remarks>
        public void Wake()
        {
            try
            {
                _pending.Release();
            }
            catch (ObjectDisposedException)
            {
                // The client went away underneath us. There is nothing left to flush,
                // which is the outcome the caller wanted anyway.
            }
        }

        public async Task RunAsync(CancellationToken token)
        {
            try
            {
                using var reader = new BoundedLineReader(_pipe, IpcProtocol.MaxMessageBytes);
                var writer = new Utf8LineWriter(_pipe);

                while (!_streaming && !token.IsCancellationRequested)
                {
                    var (present, frame) = await reader.ReadAsync(ParseRequest, token).ConfigureAwait(false);
                    if (!present) return;
                    await HandleFrameAsync(frame, writer).ConfigureAwait(false);
                }
                // Until the handshake nobody can enqueue for this client. An event
                // published during the acknowledgement has already signalled _pending.
                if (!_streaming) return;
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
                var readTask = reader.ReadAsync(ParseRequest, reading.Token).AsTask();
                Task pendingTask = _pending.WaitAsync(reading.Token);

                try
                {
                    while (!token.IsCancellationRequested && _pipe.IsConnected)
                    {
                        // Whichever comes first: a request to answer, or something to push.
                        // Neither costs anything while waiting.
                        Task completed = await Task.WhenAny(readTask, pendingTask).ConfigureAwait(false);

                        if (completed == readTask)
                        {
                            var (present, frame) = await readTask.ConfigureAwait(false);
                            if (!present) break;

                            await HandleFrameAsync(frame, writer).ConfigureAwait(false);
                            readTask = reader.ReadAsync(ParseRequest, reading.Token).AsTask();
                        }
                        else
                        {
                            // Recreated only when it actually fired, so a signal arriving
                            // while a request was being handled is not swallowed.
                            pendingTask = _pending.WaitAsync(reading.Token);
                        }

                        await FlushOutboxAsync(writer).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // A connection can end with its next read/signal still pending.
                    // Cancel and join before returning the reader's fragment buffer.
                    await reading.CancelAsync().ConfigureAwait(false);
                    try { await readTask.ConfigureAwait(false); }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // Client disconnected; entirely normal.
            }
            finally
            {
                _server.Remove(this);
                Dispose();
            }
        }

        private static (IpcRequest? Request, string? Error) ParseRequest(ReadOnlySpan<byte> line)
        {
            if (line.IsEmpty) return default;
            try
            {
                IpcRequest? request = JsonSerializer.Deserialize(line, IpcJsonContext.Default.IpcRequest);
                return (request, request is null ? "malformed request: the message is null" : null);
            }
            catch (JsonException ex) { return (null, $"malformed request: {ex.Message}"); }
        }

        private async Task HandleFrameAsync((IpcRequest? Request, string? Error) frame, Utf8LineWriter writer)
        {
            if (frame.Request is not { } request)
            {
                if (frame.Error is { } error) await WriteAsync(writer, new IpcResponse(0, false, null, error)).ConfigureAwait(false);
                return;
            }

            if (string.Equals(request.Method, "subscribe", StringComparison.Ordinal))
            {
                string? rejected = Subscribe(request.Payload);
                if (rejected is null) _streaming = true;

                await WriteAsync(writer, rejected is null
                    ? new IpcResponse(request.Id, true)
                    : new IpcResponse(request.Id, false, null, rejected)).ConfigureAwait(false);

                return;
            }

            IpcResponse response;

            try
            {
                response = _server._handler is { } handler
                    ? await handler(request, Info).ConfigureAwait(false)
                    : new IpcResponse(request.Id, false, null, "server is not ready");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A handler that throws used to take the connection down with it: the
                // exception left this method, the connection's loop read it as the
                // client having gone, and the client saw its pipe close with no reply
                // and no reason - and the daemon's log said nothing either, because the
                // failure never reached anything that logs. The request is answered
                // with the failure and the connection stays; the exception is the
                // daemon's to fix, not the client's to time out on.
                _server.HandlerFaulted?.Invoke(request.Method, ex);

                response = new IpcResponse(
                    request.Id, false, null,
                    $"the window manager failed handling '{request.Method}': {ex.GetType().Name}: {ex.Message}");
            }

            await WriteAsync(writer, response).ConfigureAwait(false);
        }

        /// <summary>Records a subscription, or explains why it was refused.</summary>
        /// <returns>Null when accepted, otherwise the reason.</returns>
        private string? Subscribe(string? topics)
        {
            if (string.IsNullOrWhiteSpace(topics) || topics == "*")
            {
                bool wasAlready;
                lock (_gate)
                {
                    wasAlready = _subscribedToAll;
                    _subscribedToAll = true;
                }

                // Counted once per client, however many times it asks.
                if (!wasAlready) lock (_server._gate) _server._subscribedToAll++;

                return null;
            }

            string[] requested = topics.Split(
                ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // Checked rather than accepted. A topic that does not exist can never fire,
            // so telling the client it worked leaves them waiting for something that
            // was never going to arrive - and a misspelling is the likeliest cause.
            string[] unknown = [.. requested.Where(t => !IpcProtocol.Topics.Contains(t))];

            if (unknown.Length > 0)
            {
                return $"unknown topic(s): {string.Join(", ", unknown)}. " +
                       $"Known topics: {string.Join(", ", IpcProtocol.Topics.Order())}.";
            }

            List<string> added = [];

            lock (_gate)
            {
                if (_subscriptions.Count + requested.Length > IpcProtocol.MaxSubscriptionsPerClient)
                    return $"too many subscriptions; the limit is {IpcProtocol.MaxSubscriptionsPerClient}.";

                // Only the ones that were not already held, so a client repeating a
                // subscription does not leave the topic registered twice and therefore
                // never released.
                foreach (string topic in requested)
                    if (_subscriptions.Add(topic)) added.Add(topic);
            }

            if (added.Count > 0)
            {
                lock (_server._gate)
                    foreach (string topic in added) _server.AddSubscriber(topic);
            }

            return null;
        }

        private async Task FlushOutboxAsync(Utf8LineWriter writer)
        {
            bool resync;

            lock (_gate)
            {
                resync = _needsResync;
                _needsResync = false;

                if (!resync && _outbox.Count == 0) return;

                // The writer owns this batch until the next swap. Producers use the
                // empty second queue; no allocation or lock is held across pipe I/O.
                (_sending, _outbox) = (_outbox, _sending);
            }

            while (_sending.TryDequeue(out string? message))
                await writer.WriteLineAsync(message).ConfigureAwait(false);

            // Sent after whatever survived, so a client that acts on it re-reads a
            // world at least as new as the events it just processed.
            if (resync)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(
                    new IpcEvent(IpcProtocol.ResyncTopic, "{}"),
                    IpcJsonContext.Default.IpcEvent)).ConfigureAwait(false);
            }

            await writer.FlushAsync().ConfigureAwait(false);
        }

        private static async Task WriteAsync(Utf8LineWriter writer, IpcResponse response)
        {
            await writer.WriteAsync(response, IpcJsonContext.Default.IpcResponse).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _pipe.Dispose(); } catch (IOException) { }
        }
    }
}

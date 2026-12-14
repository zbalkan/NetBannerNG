using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using H.Formatters;
using H.Pipes;
using H.Pipes.AccessControl;
using H.Pipes.Args;
using NetBannerNG.Common;
using NetBannerNG.Common.Extensions;
using NetBannerNG.Common.NamedPipes;
using Polly;
using Polly.Timeout;

namespace NetBannerNG.Watchdog
{
    /// <summary>
    ///     Named pipe server based on H.Pipes library. Check the reference article for more.
    /// </summary>
    /// <see href="https://erikengberg.com/named-pipes-in-net-6-with-tray-icon-and-service/"/>
    internal sealed class NamedPipeServer : IAsyncDisposable
    {
        // H.Pipes identity metadata is not available for every valid connection.
        // This fallback is safe only after the session-bound pipe name and its ACL,
        // restricted to the active interactive user's SID, have been validated.
        private const bool EnableAclBoundIdentityFallback = true;
        private readonly SingleConnectionPipeServer<PipeMessage> _server;
        private readonly uint _sessionId;

        private sealed class AuthorizedClientContext
        {
            public string PipeName { get; set; } = string.Empty;
            public object? Connection { get; set; }
        }

        private AuthorizedClientContext? _authorizedClient;
        private readonly object _authorizedClientSync = new();
        private readonly AsyncTimeoutPolicy _timeoutPolicy;
        private readonly TaskScheduler _scheduler = TaskScheduler.Default;
        private readonly TimeSpan _startTimeout;
        private volatile bool _isFaulted;

        // Forwarded client logs land in the Application log under the service's source.
        // Bound them so the session user cannot flood the log through the pipe.
        internal const int MaxForwardedLogsPerWindow = 30;
        internal static readonly TimeSpan ForwardedLogWindow = TimeSpan.FromMinutes(1);
        private readonly object _forwardedLogSync = new();
        private DateTime _forwardedLogWindowStartUtc = DateTime.MinValue;
        private int _forwardedLogCount;

        private NamedPipeServer(uint sessionId, SecurityIdentifier interactiveUserSid, int timeout)
        {
            _sessionId = sessionId;
            _startTimeout = TimeSpan.FromMilliseconds(timeout);
            Program.Log.LogInformation(EventLogCatalog.PipeIdentityFallbackMode, EnableAclBoundIdentityFallback);
            var pipeName = PipeNaming.ForSession(sessionId);
            _server = new SingleConnectionPipeServer<PipeMessage>(pipeName, new MessagePackFormatter());
            _server.SetPipeSecurity(PipeSecurityPolicy.CreateDefaultServerSecurity(interactiveUserSid));

            _server.ClientConnected += OnClientConnected!;
            _server.ClientDisconnected += OnClientDisconnected!;
            _server.MessageReceived += OnMessageReceived!;
            _server.ExceptionOccurred += OnExceptionOccurred!;

            _timeoutPolicy = Policy
                .TimeoutAsync(TimeSpan.FromMilliseconds(timeout), (context, timespan, task) => {
                    _ = task.ContinueWith(t => {
                        if (t.IsFaulted)
                        {
                            Program.Log.LogInformation(EventLogCatalog.PipeTimeoutCallback, context.PolicyKey, context.OperationKey, timespan.TotalSeconds, t.Exception!);
                        }
                        else
                        {
                            Program.Log.LogInformation(EventLogCatalog.PipeTimeoutTaskCompleted);
                        }
                    },
                      scheduler: _scheduler);

                    return Task.CompletedTask;
                });
        }

        internal static bool TryCreate(uint sessionId, out NamedPipeServer? server, int timeout = 10000)
        {
            if (!PrivilegeHelper.TryGetActiveUserSid(out var interactiveUserSid) || interactiveUserSid == null)
            {
                server = null;
                return false;
            }

            server = new NamedPipeServer(sessionId, interactiveUserSid, timeout);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        ///     True once the listener has reported a failure it cannot recover from. H.Pipes stops its
        ///     listen loop after such an error (for example UnauthorizedAccessException when another
        ///     process already owns the pipe name) without surfacing it through IsStarted.
        /// </summary>
        internal bool IsFaulted => _isFaulted;


        internal async Task InitializeAsync()
        {
            // StartAsync waits for the first pipe instance to be created. If creation fails with
            // anything other than IOException, H.Pipes' listen loop exits without completing that
            // wait, so an unbounded StartAsync can hang the watchdog forever (e.g. a squatted name).
            using var startTimeout = new CancellationTokenSource(_startTimeout);
            await _server.StartAsync(startTimeout.Token).ConfigureAwait(false);
            Debug.WriteLine($"Created pipe: {_server.PipeName}");
        }

        private void OnClientConnected(object o, ConnectionEventArgs<PipeMessage> args)
        {
            var connectionTask = OnClientConnectedAsync(args);
            _ = connectionTask.ContinueWith(task => Program.Log.LogError(EventLogCatalog.PipeExceptionOccurred, task.Exception?.GetMessageStack() ?? "Unknown async connection error"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                _scheduler);
        }

        private async Task OnClientConnectedAsync(ConnectionEventArgs<PipeMessage> args)
        {
            if (!TryBuildAuthorizedClient(args.Connection.PipeName, args.Connection, out var authorizedClient))
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientAuthorizationRejected, _sessionId, args.Connection.PipeName);
                ServiceHost.ReportDeniedClient();
                Debug.WriteLine($"[PipeServer] ClientRejected expected_session={_sessionId} pipe={args.Connection.PipeName}");

                // SingleConnectionPipeServer will not accept another client while this
                // connection remains open. Explicitly stop rejected clients so a process
                // from another session cannot reserve the endpoint and starve the UI.
                await args.Connection.StopAsync().ConfigureAwait(false);
                return;
            }
            // Connection callbacks are raised on thread-pool threads; guard authoritative client binding.
            lock (_authorizedClientSync) { _authorizedClient = authorizedClient; }

            Program.Log.LogInformation(EventLogCatalog.PipeClientAuthorizationAccepted, _sessionId, args.Connection.PipeName);
            Program.Log.LogInformation(EventLogCatalog.PipeClientConnected, args.Connection.PipeName);
            Debug.WriteLine($"Client {args.Connection.PipeName} is now connected!");
            Debug.WriteLine($"[PipeServer]  ClientConnected pipe={args.Connection.PipeName}");
            Debug.WriteLine("Checking child process owner.");
            var isAdmin = false;
#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                isAdmin = PrivilegeHelper.IsSessionOwnerAdmin;
            }
            catch (Exception ex)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeSessionAdminQueryFailed, ex.GetMessageStack());
            }
#pragma warning restore CA1031 // Do not catch general exception types
            Debug.WriteLine($"Child process owner has admin rights: {isAdmin}");

#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                var bootstrapMessage = new PipeMessage
                {
                    Action = ActionType.IsAdmin,
                    Text = $"{isAdmin}"
                };
                bootstrapMessage.Checksum = PipeMessageChecksum.Compute(bootstrapMessage);
                await _timeoutPolicy
                    .ExecuteAsync(
                        (_, token) => args.Connection.WriteAsync(bootstrapMessage, token),
                        new Context($"{nameof(NamedPipeServer)}.{nameof(OnClientConnectedAsync)}.{nameof(args.Connection.WriteAsync)}"),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                Debug.WriteLine($"[PipeServer]  BootstrapSent action={bootstrapMessage.Action} checksum_len={bootstrapMessage.Checksum?.Length ?? 0} checksum={ByteArrayToString(bootstrapMessage.Checksum!)}");
            }
            catch (IOException ex)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeBootstrapDisconnected, ex.GetMessageStack());
                Debug.WriteLine($"[PipeServer]  BootstrapSendFailed error={ex.Message}");
            }
            catch (InvalidOperationException ex)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeBootstrapClientNotConnected, ex.GetMessageStack());
                Debug.WriteLine($"[PipeServer]  BootstrapSendSkipped reason=ClientNotConnected error={ex.Message}");
            }
            catch (Exception ex)
            {
                Program.Log.LogError(EventLogCatalog.PipeExceptionOccurred, ex.GetMessageStack());
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }

        private void OnClientDisconnected(object o, ConnectionEventArgs<PipeMessage> args)
        {
            // Disconnect can race with inbound messages; clear the authorized reference atomically.
            lock (_authorizedClientSync) { _authorizedClient = null; }
            ServiceHost.ReportConnectionChurn();
            Program.Log.LogInformation(EventLogCatalog.PipeClientDisconnected, args.Connection.PipeName);
            Program.Log.LogInformation(EventLogCatalog.PipeAutoRestartDisabled);
            Debug.WriteLine($"[PipeServer]  ClientDisconnected pipe={args.Connection.PipeName}");
        }

        private void OnExceptionOccurred(object o, ExceptionEventArgs args)
        {
            if (args.Exception is UnauthorizedAccessException)
            {
                _isFaulted = true;
            }
            Program.Log.LogError(EventLogCatalog.PipeExceptionOccurred, args.Exception.GetMessageStack());
            Debug.WriteLine($"Exception occurred in pipe: {args.Exception.GetMessageStack()}");
        }

        private void OnMessageReceived(object sender, ConnectionMessageEventArgs<PipeMessage> args)
        {
            AuthorizedClientContext? authorizedClient;
            // Snapshot under lock so revalidation checks operate on a consistent authorized-client view.
            lock (_authorizedClientSync) { authorizedClient = _authorizedClient; }
            if (authorizedClient == null)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundRejectedUnauthorizedSession, _sessionId, args.Connection.PipeName);
                return;
            }
            if (!string.Equals(authorizedClient.PipeName, args.Connection.PipeName, StringComparison.Ordinal))
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundRejectedUnauthorizedSession, _sessionId, args.Connection.PipeName);
                return;
            }
            if (!IsAuthorizedConnectionInstance(authorizedClient.Connection, args.Connection))
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundRejectedUnauthorizedSession, _sessionId, args.Connection.PipeName);
                ServiceHost.ReportDeniedInbound();
                return;
            }

            var activeSessionId = PrivilegeHelper.GetInteractiveSessionId();
            if (activeSessionId != _sessionId)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundSessionRevalidationFailed, _sessionId, activeSessionId, args.Connection.PipeName);
                ServiceHost.ReportDeniedInbound();
                return;
            }

            if (!PrivilegeHelper.TryGetActiveUserSid(out var activeUserSid) || activeUserSid == null || !AuthorizeClient(args.Connection, activeUserSid, args.Connection.PipeName))
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundIdentityRevalidationFailed, _sessionId, args.Connection.PipeName);
                ServiceHost.ReportDeniedInbound();
                return;
            }

            if (args.Message == null)
            {
                return;
            }

            if (!PipeMessageValidator.IsValidInboundClientMessage(args.Message))
            {
                Program.Log.LogWarning(EventLogCatalog.PipeInboundRejected);
                Debug.WriteLine($"[PipeServer]  InboundRejected action={args.Message.Action} text_len={args.Message.Text?.Length ?? 0} checksum_len={args.Message.Checksum.Length} checksum={ByteArrayToString(args.Message.Checksum)}");
                return;
            }

            switch (args.Message)
            {
                case { Action: ActionType.Ready }:
                    ServiceHost.ReportChildReady(_sessionId);
                    Program.Log.LogInformation(EventLogCatalog.PipeClientReady, _sessionId, args.Connection.PipeName);
                    break;

                case { Action: ActionType.SendLog }:
                    if (!TryConsumeForwardedLogBudget(args.Connection.PipeName))
                    {
                        break;
                    }

                    var forwardedLogEntry = CreateClientForwardedLogEntry(args.Connection.PipeName, args.Message.Text);
                    Program.Log.LogInformation(forwardedLogEntry.EventId, forwardedLogEntry.Message);
                    Debug.WriteLine($"[PipeServer]  InboundAccepted action={args.Message.Action} text_len={args.Message.Text?.Length ?? 0}");
                    break;

                default:
                    Program.Log.LogWarning(EventLogCatalog.PipeUnknownActionType, args.Message.Action);
                    break;
            }
        }

        private bool TryConsumeForwardedLogBudget(string pipeName)
        {
            bool allowed;
            bool firstDrop;
            lock (_forwardedLogSync)
            {
                (allowed, firstDrop, _forwardedLogWindowStartUtc, _forwardedLogCount) =
                    EvaluateForwardedLogBudget(DateTime.UtcNow, _forwardedLogWindowStartUtc, _forwardedLogCount);
            }

            if (firstDrop)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientLogRateLimited, pipeName, MaxForwardedLogsPerWindow, ForwardedLogWindow.TotalSeconds);
            }

            return allowed;
        }

        internal static (bool Allowed, bool FirstDrop, DateTime WindowStartUtc, int Count) EvaluateForwardedLogBudget(DateTime nowUtc, DateTime windowStartUtc, int count)
        {
            if (nowUtc - windowStartUtc >= ForwardedLogWindow || nowUtc < windowStartUtc)
            {
                windowStartUtc = nowUtc;
                count = 0;
            }

            count++;
            return (count <= MaxForwardedLogsPerWindow, count == MaxForwardedLogsPerWindow + 1, windowStartUtc, count);
        }

        private static string ByteArrayToString(byte[] ba)
        {
            var hex = new StringBuilder(ba.Length * 2);
            foreach (var b in ba)
            {
                hex.AppendFormat(CultureInfo.InvariantCulture, "{0:x2}", b);
            }

            return hex.ToString();
        }

        private bool TryBuildAuthorizedClient(string? connectedPipeName, object connection, out AuthorizedClientContext authorizedClient)
        {
            authorizedClient = null!;
            if (string.IsNullOrWhiteSpace(connectedPipeName))
            {
                return false;
            }
            var activeSessionId = PrivilegeHelper.GetInteractiveSessionId();
            if (!IsAuthorizedClientConnection(_sessionId, connectedPipeName, activeSessionId))
            {
                return false;
            }

            if (!PrivilegeHelper.TryGetActiveUserSid(out var activeUserSid) || activeUserSid == null)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientAuthorizationRejected, _sessionId, connectedPipeName!);
                return false;
            }

            if (!AuthorizeClient(connection, activeUserSid, connectedPipeName!))
            {
                return false;
            }

#pragma warning disable CA1508 // Avoid dead conditional code
            authorizedClient = new AuthorizedClientContext
            {
                PipeName = connectedPipeName ?? string.Empty,
                Connection = connection
            };
#pragma warning restore CA1508 // Avoid dead conditional code
            return true;
        }

        // The kernel-reported client process is authoritative: its token SID and session must match
        // the supervised session. Library-exposed identity metadata (and the ACL-bound fallback) is
        // consulted only when the OS cannot report the client process at all.
        private bool AuthorizeClient(object connection, SecurityIdentifier activeUserSid, string pipeName)
        {
            if (TryAuthorizeClientProcess(connection, activeUserSid, out var authorized))
            {
                return authorized;
            }

            return TryAuthorizeClientIdentity(connection, activeUserSid, pipeName, EnableAclBoundIdentityFallback);
        }

        private bool TryAuthorizeClientProcess(object connection, SecurityIdentifier activeUserSid, out bool authorized)
        {
            authorized = false;
            if (connection is not PipeConnection<PipeMessage> { PipeStream: { } pipeStream }
                || !PipeEndpointIdentity.TryGetClientProcessId(pipeStream, out var clientProcessId))
            {
                return false;
            }

            if (!PipeEndpointIdentity.TryGetClientSessionId(pipeStream, out var clientSessionId) || clientSessionId != _sessionId)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientProcessIdentityRejected, _sessionId, clientProcessId, clientSessionId, "SessionMismatch");
                return true;
            }

            if (!Common.ProcessHelper.TryGetProcessUserSid(clientProcessId, out var clientSid) || clientSid == null)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientProcessIdentityRejected, _sessionId, clientProcessId, clientSessionId, "TokenUnavailable");
                return true;
            }

            authorized = clientSid == activeUserSid;
            if (!authorized)
            {
                Program.Log.LogWarning(EventLogCatalog.PipeClientProcessIdentityRejected, _sessionId, clientProcessId, clientSessionId, "UserMismatch");
            }

            return true;
        }

        internal static EventLogManager.PendingEntry CreateClientForwardedLogEntry(string pipeName, string? text)
        {
            var sanitizedText = PipeLogSanitizer.SanitizeForSingleLineLog(text);
            var message = EventLogCatalog.PipeClientForwardedLog.Format(pipeName, Environment.NewLine, sanitizedText);
            return new EventLogManager.PendingEntry(EventLogEntryType.Information, message, EventLogCatalog.PipeClientForwardedLog.EventId);
        }

        internal static bool IsAuthorizedClientConnection(uint expectedSessionId, string? connectedPipeName, uint activeSessionId) => string.Equals(PipeNaming.ForSession(expectedSessionId), connectedPipeName, StringComparison.OrdinalIgnoreCase)
                && activeSessionId == expectedSessionId;

        private static bool TryResolveImpersonatedSid(object connection, Type connectionType, out SecurityIdentifier? sid)
        {
            sid = null;
            var method = connectionType.GetMethod(
                "GetImpersonationUserName",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
            {
                return false;
            }

#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                if (method.Invoke(connection, parameters: null) is not string accountName || string.IsNullOrWhiteSpace(accountName))
                {
                    return false;
                }

                if (new NTAccount(accountName).Translate(typeof(SecurityIdentifier)) is not SecurityIdentifier translated)
                {
                    return false;
                }

                sid = translated;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PipeServer] ImpersonationLookupFailed type={connectionType.FullName} error={ex.GetType().Name}: {ex.Message}");
                return false;
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }

        internal static bool TryAuthorizeClientIdentity(object connection, SecurityIdentifier activeUserSid, string? pipeName, bool allowIdentityFallback = false)
        {
            var connectionType = connection.GetType();
            var userSidProperty = connectionType.GetProperty("UserSid", BindingFlags.Instance | BindingFlags.Public);
            if (userSidProperty?.GetValue(connection) is SecurityIdentifier sidValue)
            {
                return sidValue == activeUserSid;
            }

            if (userSidProperty?.GetValue(connection) is string sidText && !string.IsNullOrWhiteSpace(sidText))
            {
                return string.Equals(sidText, activeUserSid.Value, StringComparison.OrdinalIgnoreCase);
            }

            // H.Pipes 15 exposes the client identity through a method, not a property.
            // PipeConnection<T>.GetImpersonationUserName() forwards to NamedPipeServerStream
            // and returns the account name of the connected client; translate to a SID and
            // compare against the interactive user. The pipe ACL (CreateDefaultServerSecurity)
            // already restricts who can open the pipe, so this is the in-process gate that
            // proves which authorized principal we are talking to.
            if (TryResolveImpersonatedSid(connection, connectionType, out var impersonatedSid))
            {
                return impersonatedSid == activeUserSid;
            }

            if (!allowIdentityFallback)
            {
                return false;
            }

            var userNameProperty = connectionType.GetProperty("UserName", BindingFlags.Instance | BindingFlags.Public)
                ?? connectionType.GetProperty("ImpersonationUserName", BindingFlags.Instance | BindingFlags.Public);
            if (userNameProperty?.GetValue(connection) is string userNameValue && !string.IsNullOrWhiteSpace(userNameValue))
            {
                // Compare against the supervised session user, not the watchdog's own identity
                // (LocalSystem in production), which would reject every legitimate client.
                return TryTranslateToSid(userNameValue, out var userNameSid) && userNameSid == activeUserSid;
            }

            // H.Pipes can omit identity metadata for a valid connection. The caller enables
            // this fallback only after validating the session-bound pipe name and the pipe ACL,
            // which permits the active interactive user SID and no generic interactive principal.
            Program.Log.LogWarning(EventLogCatalog.PipeIdentityFallbackUsed, connectionType.FullName ?? connectionType.Name, pipeName ?? string.Empty, "Connection did not expose SID or username metadata; allowing because the ACL-bound session gate succeeded.");
            return true;
        }

        private static bool TryTranslateToSid(string accountName, out SecurityIdentifier? sid)
        {
            sid = null;
#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                sid = new NTAccount(accountName).Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
                return sid != null;
            }
            catch (IdentityNotMappedException)
            {
                return false;
            }
            catch (SystemException)
            {
                // NTAccount.Translate reports lookup failures (Win32 errors) as SystemException.
                return false;
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }

        internal static bool TryAuthorizeClientIdentity(object connection, SecurityIdentifier activeUserSid, bool allowInteractiveUserNameFallback = false) =>
            TryAuthorizeClientIdentity(connection, activeUserSid, string.Empty, allowInteractiveUserNameFallback);

        internal static bool IsAuthorizedConnectionInstance(object? authorizedConnection, object? inboundConnection) => authorizedConnection != null && ReferenceEquals(authorizedConnection, inboundConnection);
    }
}
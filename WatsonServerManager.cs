using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using WatsonWebserver;
using WatsonWebserver.Core;
using WatsonWebserver.Core.WebSockets;

namespace BardAfar
{
    /// <summary>
    /// Create a web server that does three things:
    /// 1) Accepts websocket connections and broadcasts to connected clients.
    /// 2) Serves a static HTML page.
    /// 3) Serves up static files.
    /// </summary>
    /// <remarks>
    /// This class makes heavy use of Watson Web Server: 
    /// https://github.com/dotnet/watsonwebserver
    /// </remarks>
    internal class WatsonServerManager
    {
        private Webserver? ServerPrimary;
        private Webserver? ServerSecondary;
        private ConcurrentDictionary<Guid, WebSocketSession> SessionsPrimary = new();
        private ConcurrentDictionary<Guid, WebSocketSession> SessionsSecondary = new();

        /// <summary>
        /// Returns whether the server is running.
        /// </summary>
        public bool IsListening
        {
            get
            {
                return (ServerPrimary != null && ServerPrimary.IsListening)
                    || (ServerSecondary != null && ServerSecondary.IsListening);
            }
        }

        /// <summary>
        /// Create and start the server.
        /// </summary>
        /// <param name="host">
        /// The host name or IP address to listen on.
        /// Use can use prefixes like +, *, or ::
        /// Or leave empty or null to listen on all addresses, IPv4 and IPv6.</param>
        /// <param name="port">The port to listen on.</param>
        /// <param name="clientPageConent">The HTML of the client page.</param>
        /// <param name="soundFilePath">The full path to the directory containing sound files.</param>
        public WatsonServerManager(string host, ushort port, string clientPageConent, string soundFilePath, CancellationToken cancellationToken)
        {
            // Check inputs:
            if (clientPageConent == null) throw new ArgumentNullException(nameof(clientPageConent));
            if (soundFilePath == null) throw new ArgumentNullException(nameof(soundFilePath));
            if (String.IsNullOrWhiteSpace(clientPageConent)) throw new ArgumentException(nameof(clientPageConent));
            if (!Directory.Exists(soundFilePath)) throw new DirectoryNotFoundException(nameof(soundFilePath));
            // Check host, may as well use our existing validator:
            var hostOrIpvalidator = new ValidationRuleHostOrIp();
            var validationResult = hostOrIpvalidator.Validate(host, CultureInfo.InvariantCulture);
            if (!validationResult.IsValid)
            {
                throw new ArgumentException(nameof(host));
            }

            // Create server:
            if (String.IsNullOrEmpty(host))
            {
                // Blank host name? Then create two servers to cover IPv4 and IPv6:
                ServerPrimary = SetupServer("*", port, HandleWebSocketPrimary, clientPageConent, soundFilePath);
                ServerPrimary.Start();
                ServerSecondary = SetupServer("::", port, HandleWebSocketSecondary, clientPageConent, soundFilePath);
                ServerSecondary.Start();
            }
            else
            {
                // Host name specified? Then create as per that host:
                ServerPrimary = SetupServer(host, port, HandleWebSocketPrimary, clientPageConent, soundFilePath);
                ServerPrimary.Start();
                ServerSecondary = null;
            }
        }

        /// <summary>
        /// Broadcasts a message to all connected clients.
        /// </summary>
        public async void Broadcast(string message)
        {
            if (IsListening)
            {
                foreach (var session in SessionsPrimary.Values)
                {
                    if (session.IsConnected)
                    {
                        await session.SendTextAsync(message, CancellationToken.None);
                    }
                }
                foreach (var session in SessionsSecondary.Values)
                {
                    if (session.IsConnected)
                    {
                        await session.SendTextAsync(message, CancellationToken.None);
                    }
                }
            }
        }

        /// <summary>
        /// Closes the WebSocket server(s).
        /// </summary>
        public void Close()
        {
            if (ServerPrimary != null)
            {
                ServerPrimary.Stop();
                ServerPrimary.Dispose();
            }
            if (ServerSecondary != null)
            {
                ServerSecondary.Stop();
                ServerSecondary.Dispose();
            }
        }

        // Setup a server.
        private Webserver SetupServer(string host, ushort port, Func<HttpContextBase, WebSocketSession, Task> webSocketFunc, string clientPageConent, string soundFilePath)
        {
            WebserverSettings settings = new WebserverSettings(host, port);
            settings.WebSockets.Enable = true;
            Webserver server = new Webserver(settings, DefaultRoute);
            server.WebSocket(Settings.Default.UrlPathWebSocket, webSocketFunc);
            string audioUrlPrefix = NormalizeUrlPrefix(Settings.Default.UrlPathFiles);

            // Register a custom HTTP route for serving audio files.
            // This replaces Watson's built-in static content handler, which does not
            // reliably handle all URL-encoded filenames (particularly UTF-8 and emoji).
            // The custom handler decodes and validates each path segment before opening
            // the file, then streams it directly to the client.
            server.Routes.PreAuthentication.Parameter.Add(
                HttpMethod.GET,
                audioUrlPrefix + "{*path}",
                async (ctx) => await HandleAudioFile(ctx, soundFilePath, audioUrlPrefix)
            );

            // Register the static content route used to serve Bard Afar's client-side files,
            // such as the HTML page, JavaScript and CSS.
            server.Routes.PreAuthentication.Static.Add(HttpMethod.GET, Settings.Default.UrlPathPage, async (HttpContextBase ctx) =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html";
                await ctx.Response.Send(clientPageConent);
            });
            return server;
        }

        // Default route, for when others fail.
        private async Task DefaultRoute(HttpContextBase ctx)
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.Send("Not found.");
        }

        // Handle socket connections on primary connection.
        private async Task HandleWebSocketPrimary(HttpContextBase context, WebSocketSession session)
        {
            await HandleWebSocket(SessionsPrimary, context, session);
        }

        // Handle socket connections on secondary connection.
        private async Task HandleWebSocketSecondary(HttpContextBase context, WebSocketSession session)
        {
            await HandleWebSocket(SessionsSecondary, context, session);
        }

        // Generic session-handling method:
        private async Task HandleWebSocket(ConcurrentDictionary<Guid, WebSocketSession> sessions, HttpContextBase context, WebSocketSession session)
        {
            // Put IPv6 addresses in square brackets for logging purposes:
            string remoteIp = session.RemoteIp;
            if (IPAddress.TryParse(session.RemoteIp, out var address))
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    remoteIp = "[" + session.RemoteIp + "]";
                }
            }

            sessions.TryAdd(session.Id, session);
            StaticLogger.AppendToLog(String.Format(Settings.Default.LogWebSocketConnectionOpenFormat, remoteIp, session.RemotePort));

            /*
            try
            {
                // Use a TaskCompletionSource to keep the connection open.
                // Do NOT read messages from the session. Ignore incoming data entirely.
                var tcs = new TaskCompletionSource<bool>();

                // Unbind the socket if the HTTP request/connection aborts
                using (context.Token.Register(() => tcs.TrySetResult(true)))
                {
                    await tcs.Task;
                }
            }
            */

            try
            {
                await foreach (var message in session.ReadMessagesAsync(context.Token))
                {
                    // We don't care about incoming messages.
                    // Reading them is nevertheless important because it allows
                    // Watson to observe WebSocket close/disconnect events.
                }
            }
            catch (OperationCanceledException)
            {
                // Server/request cancellation.
            }
            catch (Exception ex)
            {
                // An abnormal connection termination can arrive here.
                StaticLogger.AppendToLog(
                    $"WebSocket error from {remoteIp}:{session.RemotePort}: {ex.Message}");
            }
            finally
            {
                sessions.TryRemove(session.Id, out _);
                StaticLogger.AppendToLog(String.Format(Settings.Default.LogWebSocketConnectionCloseFormat, remoteIp, session.RemotePort));
            }
        }

        /// <summary>
        /// Normalizes a URL route prefix so that it begins and ends with a forward slash.
        /// This ensures that route matching and relative path extraction work consistently.
        /// </summary>
        /// <param name="prefix">The URL prefix to normalize.</param>
        /// <returns>The normalized URL prefix.</returns>
        private static string NormalizeUrlPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                prefix = "/";

            if (!prefix.StartsWith("/"))
                prefix = "/" + prefix;

            if (!prefix.EndsWith("/"))
                prefix += "/";

            return prefix;
        }

        /// <summary>
        /// Handles HTTP requests for audio files. Resolves and validates the requested
        /// file path, then streams the file directly to the client without loading the
        /// entire file into memory.
        /// </summary>
        /// <param name="ctx">The HTTP request context.</param>
        /// <param name="soundFilePath">The root directory containing the audio files.</param>
        /// <param name="audioUrlPrefix">The URL prefix used to access audio files.</param>
        private static async Task HandleAudioFile(
            HttpContextBase ctx,
            string soundFilePath,
            string audioUrlPrefix)
        {
            string filePath;

            if (!TryResolveAudioPath(
                ctx.Request.Url.RawWithoutQuery,
                soundFilePath,
                audioUrlPrefix,
                out filePath))
            {
                await SendNotFound(ctx);
                return;
            }

            FileStream stream;

            try
            {
                stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    65536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan
                );
            }
            catch (FileNotFoundException)
            {
                await SendNotFound(ctx);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                await SendNotFound(ctx);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                await SendNotFound(ctx);
                return;
            }
            catch (IOException)
            {
                await SendNotFound(ctx);
                return;
            }

            using (stream)
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = GetAudioContentType(filePath);

                await ctx.Response.Send(stream.Length, stream, ctx.Token);
            }
        }

        /// <summary>
        /// Resolves a URL path to a local audio file. Decodes URL-encoded path segments,
        /// supports UTF-8 filenames, and validates the resulting path to prevent access
        /// to files outside the configured audio directory.
        /// </summary>
        /// <param name="rawUrl">The raw URL path from the HTTP request.</param>
        /// <param name="soundFilePath">The root directory containing the audio files.</param>
        /// <param name="audioUrlPrefix">The URL prefix used to access audio files.</param>
        /// <param name="filePath">Receives the resolved absolute file path if successful.</param>
        /// <returns>True if the path resolves to an existing, valid file; otherwise false.</returns>
        private static bool TryResolveAudioPath(
            string rawUrl,
            string soundFilePath,
            string audioUrlPrefix,
            out string filePath)
        {
            filePath = null;

            if (string.IsNullOrEmpty(rawUrl))
                return false;

            // Remove any query string.
            int queryIndex = rawUrl.IndexOf('?');

            if (queryIndex >= 0)
                rawUrl = rawUrl.Substring(0, queryIndex);

            // Ensure the request belongs to the audio route.
            if (!rawUrl.StartsWith(audioUrlPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string relativePath = rawUrl.Substring(audioUrlPrefix.Length);

            if (string.IsNullOrEmpty(relativePath))
                return false;

            try
            {
                string rootPath = Path.GetFullPath(soundFilePath);
                string rootWithSeparator = rootPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar
                ) + Path.DirectorySeparatorChar;

                // Decode each URL segment separately. This allows UTF-8 filenames,
                // while preventing encoded slashes from changing the path structure.
                string[] segments = relativePath.Split('/');

                if (segments.Length == 0)
                    return false;

                string currentPath = rootPath;

                foreach (string rawSegment in segments)
                {
                    if (string.IsNullOrEmpty(rawSegment))
                        return false;

                    string segment = Uri.UnescapeDataString(rawSegment);

                    if (string.IsNullOrEmpty(segment) ||
                        segment == "." ||
                        segment == ".." ||
                        segment.Contains("/") ||
                        segment.Contains("\\") ||
                        segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        return false;
                    }

                    currentPath = Path.Combine(currentPath, segment);

                    // Do not allow symbolic links or junctions to escape the audio directory.
                    if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
                        return false;

                    FileAttributes attributes = File.GetAttributes(currentPath);

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return false;
                }

                string fullPath = Path.GetFullPath(currentPath);

                // Confirm that the resolved path remains inside the audio directory.
                if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (!File.Exists(fullPath))
                    return false;

                filePath = fullPath;
                return true;
            }
            catch
            {
                // Invalid URL encoding, invalid paths, or filesystem errors.
                return false;
            }
        }

        /// <summary>
        /// Determines the MIME content type to use when serving an audio file,
        /// based on its file extension.
        /// </summary>
        /// <param name="filePath">The path of the audio file.</param>
        /// <returns>The MIME content type, or application/octet-stream if the extension is unknown.</returns>
        private static string GetAudioContentType(string filePath)
        {
            switch (Path.GetExtension(filePath).ToLowerInvariant())
            {
                case ".mp3":
                    return "audio/mpeg";

                case ".wav":
                    return "audio/wav";

                case ".ogg":
                    return "audio/ogg";

                case ".oga":
                    return "audio/ogg";

                case ".opus":
                    return "audio/opus";

                case ".m4a":
                    return "audio/mp4";

                case ".aac":
                    return "audio/aac";

                case ".flac":
                    return "audio/flac";

                case ".wma":
                    return "audio/x-ms-wma";

                default:
                    return "application/octet-stream";
            }
        }

        /// <summary>
        /// Sends an HTTP 404 Not Found response to the client when a requested
        /// audio file cannot be located or accessed.
        /// </summary>
        /// <param name="ctx">The HTTP request context.</param>
        private static async Task SendNotFound(HttpContextBase ctx)
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.Send("Not found", ctx.Token);
        }
    }
}

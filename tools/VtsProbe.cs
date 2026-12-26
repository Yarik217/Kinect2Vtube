// VtsProbe — эмпирическое исследование WebSocket API VTube Studio.
// Использование:
//   VtsProbe.exe [ws-url] [json-message] [listen-ms]
// Без аргументов: подключается к ws://127.0.0.1:8001, слушает 4 сек,
// отправляет стандартный запрос аутентификации, слушает ещё 4 сек.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static class VtsProbe
{
    const int ConnectTimeoutMs = 5000;
    const int SendTimeoutMs = 5000;

    static ClientWebSocket ws;
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();

    static int Main(string[] args)
    {
        int exitCode = 0;
        try
        {
            string url = args.Length > 0 ? args[0] : "ws://127.0.0.1:8001";
            string send = args.Length > 1 ? args[1] : DefaultAuth();
            if (send.StartsWith("@")) send = File.ReadAllText(send.Substring(1));
            int preMs = args.Length > 2 ? int.Parse(args[2]) : 0;
            int postMs = args.Length > 3 ? int.Parse(args[3]) : 5000;
            Console.OutputEncoding = Encoding.UTF8;

            ws = new ClientWebSocket();
            ConnectWithDeadline(url).GetAwaiter().GetResult();
            Console.WriteLine("[probe] CONNECTED state=" + ws.State);
            bool usable = true;
            if (preMs > 0) usable = ReceiveFor(preMs, "pre");
            if (usable && !string.IsNullOrEmpty(send))
            {
                SendWithDeadline(send).GetAwaiter().GetResult();
                Console.WriteLine("[probe] SENT: " + send);
                ReceiveFor(postMs, "post");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[probe] ERROR: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            CloseSocket();
        }
        return exitCode;
    }

    static string DefaultAuth()
    {
        // Current Public API 1.0 envelope: request fields belong in data, and
        // messageType is the actual request name (not the legacy APIRequest form).
        Dictionary<string, object> data = new Dictionary<string, object>();
        data["pluginName"] = "KinectVTuber";
        data["pluginDeveloper"] = "KinectVTuber Project";
        data["authenticationToken"] = "";
        Dictionary<string, object> envelope = new Dictionary<string, object>();
        envelope["apiName"] = "VTubeStudioPublicAPI";
        envelope["apiVersion"] = "1.0";
        envelope["messageType"] = "AuthenticationRequest";
        envelope["requestID"] = "probe-" + Guid.NewGuid().ToString("N");
        envelope["data"] = data;
        return json.Serialize(envelope);
    }

    static async Task ConnectWithDeadline(string url)
    {
        Task connect = ws.ConnectAsync(new Uri(url), CancellationToken.None);
        Task completed = await Task.WhenAny(connect, Task.Delay(ConnectTimeoutMs)).ConfigureAwait(false);
        if (completed != connect)
        {
            Observe(connect);
            AbortSocket();
            throw new TimeoutException("connect timeout");
        }
        await connect.ConfigureAwait(false);
    }

    static async Task SendWithDeadline(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        Task send = ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, CancellationToken.None);
        Task completed = await Task.WhenAny(send, Task.Delay(SendTimeoutMs)).ConfigureAwait(false);
        if (completed != send)
        {
            Observe(send);
            AbortSocket();
            throw new TimeoutException("send timeout");
        }
        await send.ConfigureAwait(false);
    }

    // Returns false when the listen deadline expired.  A pending ReceiveAsync is
    // observed and the socket is aborted; it is never reused with another receive.
    static bool ReceiveFor(int ms, string tag)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            int remaining = ms - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) break;
            try
            {
                string text = ReceiveMessageWithDeadline(remaining).GetAwaiter().GetResult();
                Console.WriteLine("[" + tag + "] RX: " + text);
            }
            catch (TimeoutException)
            {
                Console.WriteLine("[" + tag + "] listen deadline expired; closing socket");
                AbortSocket();
                return false;
            }
        }
        return true;
    }

    // Decode only after EndOfMessage: WebSocket fragments may split a UTF-8
    // sequence, and a single JSON message may span many ReceiveAsync calls.
    static async Task<string> ReceiveMessageWithDeadline(int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        using (MemoryStream message = new MemoryStream())
        {
            byte[] buffer = new byte[65536];
            while (true)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) throw new TimeoutException("receive deadline");
                Task<WebSocketReceiveResult> receive = ws.ReceiveAsync(
                    new ArraySegment<byte>(buffer), CancellationToken.None);
                Task completed;
                using (CancellationTokenSource delayCancellation = new CancellationTokenSource())
                {
                    Task delay = Task.Delay(remaining, delayCancellation.Token);
                    completed = await Task.WhenAny(receive, delay).ConfigureAwait(false);
                    if (completed != receive)
                    {
                        // Do not cancel ReceiveAsync here: on ClientWebSocket that
                        // can abort the socket.  The caller closes it deliberately.
                        Observe(receive);
                        throw new TimeoutException("receive deadline");
                    }
                    delayCancellation.Cancel();
                }
                WebSocketReceiveResult r = await receive.ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("server closed: " + r.CloseStatus + " " + r.CloseStatusDescription);
                if (r.MessageType != WebSocketMessageType.Text)
                    throw new InvalidDataException("expected a text WebSocket message");
                if (r.Count > 0) message.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }

    static void Observe(Task task)
    {
        task.ContinueWith(delegate(Task completed)
        {
            // Observe faults/cancellation from an operation left pending at a deadline.
            Exception ignored = completed.Exception;
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    static void AbortSocket()
    {
        ClientWebSocket socket = ws;
        ws = null;
        if (socket == null) return;
        try { socket.Abort(); } catch { }
        try { socket.Dispose(); } catch { }
    }

    static void CloseSocket()
    {
        ClientWebSocket socket = ws;
        ws = null;
        if (socket == null) return;
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                Task close = socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                Task completed = Task.WhenAny(close, Task.Delay(2000)).GetAwaiter().GetResult();
                if (completed != close)
                {
                    Observe(close);
                    socket.Abort();
                }
            }
        }
        catch { }
        finally
        {
            try { socket.Abort(); } catch { }
            try { socket.Dispose(); } catch { }
        }
    }
}

// ParamProbe — ЧИТАЮЩАЯ проба трекинг-входов VTS (без инъекций, не конфликтует с --run).
// Auth по сохранённому токену (vts-token.txt), затем N раундов ParameterValueRequest:
// value + addedBy (какой плагин контролирует вход) + min/max/default.
// Использование: ParamProbe.exe [url] [tokenFile] [rounds]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static class ParamProbe
{
    const int ConnectTimeoutMs = 5000;
    const int SendTimeoutMs = 5000;
    const int RequestTimeoutMs = 10000;

    static ClientWebSocket _ws;
    static int _reqSeq;
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();
    static readonly byte[] ReceiveBuffer = new byte[65536];
    static MemoryStream PartialMessage;
    static Task<WebSocketReceiveResult> PendingReceive;

    static int Main(string[] args)
    {
        int exitCode = 0;
        try
        {
            string url = args.Length > 0 ? args[0] : "ws://127.0.0.1:8001";
            string tokenFile = args.Length > 1 ? args[1]
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinectVTuber", "vts-token.txt");
            int rounds = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 3;
            if (rounds < 0) throw new ArgumentOutOfRangeException("rounds");
            string token = File.ReadAllText(tokenFile).Trim();
            if (token.Length == 0) throw new InvalidDataException("empty authentication token");
            Console.WriteLine("token: " + token.Length + " chars from " + tokenFile);

            _ws = new ClientWebSocket();
            ConnectWithDeadline(url).GetAwaiter().GetResult();
            Console.WriteLine("connected");
            Authenticate(token).GetAwaiter().GetResult();
            Console.WriteLine("auth: authenticated:true (БЕЗ popup)");

            string[] names = new string[] {
                "FaceAngleX", "FaceAngleY", "FaceAngleZ",
                "FacePositionX", "FacePositionY", "FacePositionZ",
                "EyeOpenLeft", "EyeOpenRight", "EyeLeftX", "EyeLeftY",
                "MouthOpen", "MouthSmile", "CheekPuff", "BrowLeftY"
            };

            for (int round = 1; round <= rounds; round++)
            {
                Console.WriteLine("--- round " + round + " ---");
                foreach (string n in names)
                {
                    Dictionary<string, object> data = new Dictionary<string, object>();
                    data["name"] = n;
                    Dictionary<string, object> response = RequestAsync("ParameterValueRequest", data).GetAwaiter().GetResult();
                    Dictionary<string, object> d = Data(response);
                    Console.WriteLine(n.PadRight(15) + " value=" + Number(d, "value").PadLeft(10)
                        + " addedBy=" + Text(d, "addedBy").PadRight(16)
                        + " min=" + Number(d, "min") + " max=" + Number(d, "max")
                        + " def=" + Number(d, "defaultValue"));
                }
                if (round < rounds) Thread.Sleep(1500);
            }
            Console.WriteLine("probe done");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            // This probe is read-only: it never changes a parameter, so there is
            // no original value to restore.  Close only after all requests finish.
            CloseSocket();
        }
        return exitCode;
    }

    static async Task Authenticate(string token)
    {
        Dictionary<string, object> data = new Dictionary<string, object>();
        data["pluginName"] = "KinectVTuber";
        data["pluginDeveloper"] = "KinectVTuber Project";
        data["authenticationToken"] = token;
        Dictionary<string, object> response = await RequestAsync("AuthenticationRequest", data).ConfigureAwait(false);
        if (!IsAuthenticatedResponse(response))
            throw new InvalidOperationException("AuthenticationResponse did not contain boolean authenticated=true");
    }

    static bool IsAuthenticatedResponse(Dictionary<string, object> response)
    {
        object messageType;
        if (!response.TryGetValue("messageType", out messageType) ||
            !string.Equals(messageType as string, "AuthenticationResponse", StringComparison.Ordinal)) return false;
        Dictionary<string, object> data;
        if (!TryData(response, out data)) return false;
        object authenticated;
        return data.TryGetValue("authenticated", out authenticated) &&
            authenticated is bool && (bool)authenticated;
    }

    static async Task<Dictionary<string, object>> RequestAsync(string messageType, object data)
    {
        string requestId = "pv-" + (++_reqSeq);
        Dictionary<string, object> envelope = new Dictionary<string, object>();
        envelope["apiName"] = "VTubeStudioPublicAPI";
        envelope["apiVersion"] = "1.0";
        envelope["messageType"] = messageType;
        envelope["requestID"] = requestId;
        if (data != null) envelope["data"] = data;
        await SendWithDeadline(json.Serialize(envelope)).ConfigureAwait(false);

        string expectedResponse = ExpectedResponseType(messageType);
        string text = await ReadUntilAsync(requestId, expectedResponse).ConfigureAwait(false);
        Dictionary<string, object> response = ParseObject(text);
        if (response == null) throw new InvalidDataException("response is not a JSON object");
        string error;
        if (IsApiError(response, out error)) throw new InvalidOperationException(error);
        return response;
    }

    static string ExpectedResponseType(string requestType)
    {
        const string suffix = "Request";
        if (requestType.EndsWith(suffix, StringComparison.Ordinal))
            return requestType.Substring(0, requestType.Length - suffix.Length) + "Response";
        return requestType + "Response";
    }

    static async Task<string> ReadUntilAsync(string requestId, string expectedMessageType)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            int remaining = RequestTimeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("timeout waiting for " + requestId);
            string text;
            try
            {
                text = await ReceiveMessageWithDeadline(remaining).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Keep the pending receive and partial message for the next caller.
                throw;
            }
            catch
            {
                AbortSocket();
                throw;
            }
            Dictionary<string, object> response = ParseObject(text);
            if (response == null) continue; // unrelated/non-JSON event; keep listening
            object idValue;
            if (!response.TryGetValue("requestID", out idValue)) continue;
            string id = idValue as string;
            if (id == null || id != requestId) continue;

            // A matching requestID is sufficient to require a valid response type.
            object typeValue;
            if (!response.TryGetValue("messageType", out typeValue) || typeValue as string == null)
                throw new InvalidDataException("matching response has no string messageType");
            string messageType = (string)typeValue;
            if (messageType == "APIError") return text;
            if (messageType != expectedMessageType)
                throw new InvalidDataException("expected " + expectedMessageType + " but got " + messageType);
            return text;
        }
    }

    static async Task<string> ReceiveMessageWithDeadline(int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        if (PartialMessage == null) PartialMessage = new MemoryStream();
        while (true)
        {
            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("receive deadline");
            if (PendingReceive == null)
                PendingReceive = _ws.ReceiveAsync(new ArraySegment<byte>(ReceiveBuffer), CancellationToken.None);
            Task completed;
            using (CancellationTokenSource delayCancellation = new CancellationTokenSource())
            {
                Task delay = Task.Delay(remaining, delayCancellation.Token);
                completed = await Task.WhenAny(PendingReceive, delay).ConfigureAwait(false);
                if (completed != PendingReceive)
                {
                    // Do not cancel ReceiveAsync.  It remains pending and can be
                    // awaited by a later request or by the finally-restore path.
                    throw new TimeoutException("receive deadline");
                }
                delayCancellation.Cancel();
            }
            Task<WebSocketReceiveResult> receiveTask = PendingReceive;
            PendingReceive = null;
            WebSocketReceiveResult r = await receiveTask.ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("ws closed by server: " + r.CloseStatus);
            if (r.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("expected a text WebSocket message");
            if (r.Count > 0) PartialMessage.Write(ReceiveBuffer, 0, r.Count);
            if (r.EndOfMessage)
            {
                string text = Encoding.UTF8.GetString(PartialMessage.ToArray());
                PartialMessage.Dispose();
                PartialMessage = null;
                return text;
            }
        }
    }

    static async Task ConnectWithDeadline(string url)
    {
        Task connect = _ws.ConnectAsync(new Uri(url), CancellationToken.None);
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
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Task send = _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        Task completed = await Task.WhenAny(send, Task.Delay(SendTimeoutMs)).ConfigureAwait(false);
        if (completed != send)
        {
            Observe(send);
            AbortSocket();
            throw new TimeoutException("send timeout");
        }
        await send.ConfigureAwait(false);
    }

    static Dictionary<string, object> ParseObject(string text)
    {
        try { return json.Deserialize<Dictionary<string, object>>(text); }
        catch { return null; }
    }

    static bool TryData(Dictionary<string, object> response, out Dictionary<string, object> data)
    {
        data = null;
        object value;
        if (!response.TryGetValue("data", out value)) return false;
        data = value as Dictionary<string, object>;
        return data != null;
    }

    static Dictionary<string, object> Data(Dictionary<string, object> response)
    {
        Dictionary<string, object> data;
        if (!TryData(response, out data)) throw new InvalidDataException("response has no data object");
        return data;
    }

    static bool IsApiError(Dictionary<string, object> response, out string error)
    {
        error = null;
        object type;
        if (!response.TryGetValue("messageType", out type) || type as string != "APIError") return false;
        Dictionary<string, object> data;
        if (TryData(response, out data))
        {
            object id, message;
            data.TryGetValue("errorID", out id);
            data.TryGetValue("message", out message);
            error = "APIError errorID=" + Convert.ToString(id, CultureInfo.InvariantCulture) + ": " +
                Convert.ToString(message, CultureInfo.InvariantCulture);
        }
        else error = "APIError without data";
        return true;
    }

    static string Text(Dictionary<string, object> data, string field)
    {
        object value;
        return data.TryGetValue(field, out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }

    static string Number(Dictionary<string, object> data, string field)
    {
        object value;
        if (!data.TryGetValue(field, out value) || value == null) return "?";
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture); }
        catch { return Convert.ToString(value, CultureInfo.InvariantCulture); }
    }

    static void Observe(Task task)
    {
        task.ContinueWith(delegate(Task completed)
        {
            Exception ignored = completed.Exception;
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    static void AbortSocket()
    {
        ResetReceiveState();
        ClientWebSocket socket = _ws;
        _ws = null;
        if (socket == null) return;
        try { socket.Abort(); } catch { }
        try { socket.Dispose(); } catch { }
    }

    static void ResetReceiveState()
    {
        if (PendingReceive != null)
        {
            Observe(PendingReceive);
            PendingReceive = null;
        }
        if (PartialMessage != null)
        {
            try { PartialMessage.Dispose(); } catch { }
            PartialMessage = null;
        }
    }

    static void CloseSocket()
    {
        ResetReceiveState();
        ClientWebSocket socket = _ws;
        _ws = null;
        if (socket == null) return;
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                Task close = socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
                Task completed = Task.WhenAny(close, Task.Delay(2000)).GetAwaiter().GetResult();
                if (completed != close) { Observe(close); socket.Abort(); }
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

// HoldProbe — визуальная изоляция: удерживаем FaceAngleX=+25 (4 c), затем Y, затем Z
// (по 4 c), затем обнуление. Пользователь смотрит на модель и отвечает, что делала голова.
// Original values are read before the first injection and restored in finally.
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

static class HoldProbe
{
    const int ConnectTimeoutMs = 5000;
    const int SendTimeoutMs = 5000;
    const int RequestTimeoutMs = 10000;

    static readonly string[] Ids = new string[] { "FaceAngleX", "FaceAngleY", "FaceAngleZ" };
    static ClientWebSocket _ws;
    static int _seq;
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();
    static readonly byte[] ReceiveBuffer = new byte[65536];
    static MemoryStream PartialMessage;
    static Task<WebSocketReceiveResult> PendingReceive;
    static readonly Dictionary<string, double> OriginalValues = new Dictionary<string, double>();
    static readonly HashSet<string> Touched = new HashSet<string>(StringComparer.Ordinal);

    static int Main(string[] args)
    {
        int exitCode = 0;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            string url = args.Length > 0 ? args[0] : "ws://127.0.0.1:8001";
            string tokenFile = args.Length > 1 ? args[1]
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinectVTuber", "vts-token.txt");
            string token = File.ReadAllText(tokenFile).Trim();
            if (token.Length == 0) throw new InvalidDataException("empty authentication token");

            _ws = new ClientWebSocket();
            ConnectWithDeadline(url).GetAwaiter().GetResult();
            Authenticate(token).GetAwaiter().GetResult();
            Console.WriteLine("auth ok");

            foreach (string id in Ids)
                OriginalValues[id] = GetParameterValueAsync(id).GetAwaiter().GetResult();

            Hold("FaceAngleX", 25, 4000);   // pitch up
            Hold("FaceAngleY", 25, 4000);   // yaw
            Hold("FaceAngleZ", 25, 4000);   // roll
            Hold("FaceAngleX", -25, 4000);  // pitch down
            Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " hold probe done");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            // Restore the values captured before testing, including after a timeout
            // or an exception partway through a hold.
            foreach (string id in Ids)
            {
                if (!Touched.Contains(id) || !OriginalValues.ContainsKey(id)) continue;
                if (_ws == null)
                {
                    Console.Error.WriteLine("FAIL: cannot restore " + id + "; socket is already closed");
                    exitCode = 1;
                    break;
                }
                try
                {
                    InjectAsync(id, OriginalValues[id]).GetAwaiter().GetResult();
                    Console.WriteLine("restored " + id + "=" + OriginalValues[id].ToString("R", CultureInfo.InvariantCulture));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("FAIL: restore " + id + ": " + ex.GetType().Name + ": " + ex.Message);
                    exitCode = 1;
                    if (_ws == null) break;
                }
            }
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

    static async Task<double> GetParameterValueAsync(string name)
    {
        Dictionary<string, object> data = new Dictionary<string, object>();
        data["name"] = name;
        Dictionary<string, object> response = await RequestAsync("ParameterValueRequest", data).ConfigureAwait(false);
        Dictionary<string, object> responseData = Data(response);
        object value;
        if (!responseData.TryGetValue("value", out value)) throw new InvalidDataException("ParameterValueResponse has no value");
        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    static void Hold(string id, double value, int ms)
    {
        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " HOLD " + id + "=" +
            value.ToString(CultureInfo.InvariantCulture) + " (" + ms + " ms)");
        Touched.Add(id); // mark before send because a timeout does not prove the server did not apply it
        InjectAsync(id, value).GetAwaiter().GetResult();
        Thread.Sleep(ms);
        // Restore this input's original value between holds; finally repeats it on errors.
        InjectAsync(id, OriginalValues[id]).GetAwaiter().GetResult();
        Thread.Sleep(500);
    }

    static async Task InjectAsync(string id, double value)
    {
        Dictionary<string, object> parameter = new Dictionary<string, object>();
        parameter["id"] = id;
        parameter["value"] = value;
        parameter["weight"] = 1.0;
        Dictionary<string, object> data = new Dictionary<string, object>();
        data["faceFound"] = true;
        data["parameterValues"] = new object[] { parameter };
        data["mode"] = "set";
        await RequestAsync("InjectParameterDataRequest", data).ConfigureAwait(false);
    }

    static async Task<Dictionary<string, object>> RequestAsync(string messageType, object data)
    {
        string requestId = "hp-" + (++_seq);
        Dictionary<string, object> envelope = new Dictionary<string, object>();
        envelope["apiName"] = "VTubeStudioPublicAPI";
        envelope["apiVersion"] = "1.0";
        envelope["messageType"] = messageType;
        envelope["requestID"] = requestId;
        if (data != null) envelope["data"] = data;
        await SendWithDeadline(json.Serialize(envelope)).ConfigureAwait(false);

        string text = await ReadUntilAsync(requestId, ExpectedResponseType(messageType)).ConfigureAwait(false);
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
            if (response == null) continue;
            object idValue;
            if (!response.TryGetValue("requestID", out idValue)) continue;
            string id = idValue as string;
            if (id == null || id != requestId) continue;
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
                    // Do not cancel ReceiveAsync; a later restore can reuse it.
                    throw new TimeoutException("receive deadline");
                }
                delayCancellation.Cancel();
            }
            Task<WebSocketReceiveResult> receiveTask = PendingReceive;
            PendingReceive = null;
            WebSocketReceiveResult r = await receiveTask.ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("ws closed: " + r.CloseStatus);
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

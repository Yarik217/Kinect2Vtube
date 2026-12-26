// RunProtocolTest — end-to-end тест WebSocket API VTube Studio (Public API 1.0).
// Последовательность: AuthenticationTokenRequest (popup!) -> AuthenticationRequest ->
// APIStateRequest -> CurrentModelRequest -> Live2DParameterListRequest -> InjectParameterDataRequest.
// Компиляция: csc /platform:x64 /r:System.Web.Extensions.dll RunProtocolTest.cs
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static class RunProtocolTest
{
    const string ApiName = "VTubeStudioPublicAPI";
    const string ApiVersion = "1.0";
    const string PluginName = "KinectVTuber";
    const string PluginDeveloper = "KinectVTuber Project";
    const int ConnectTimeoutMs = 5000;
    const int SendTimeoutMs = 5000;

    static ClientWebSocket ws;
    static readonly JavaScriptSerializer jss = new JavaScriptSerializer();
    static int reqCounter;
    static readonly byte[] ReceiveBuffer = new byte[2097152];
    static MemoryStream PartialMessage;
    static Task<WebSocketReceiveResult> PendingReceive;

    sealed class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
    }

    sealed class ParameterTarget
    {
        public string Name;
        public double OriginalValue;
    }

    static int Main(string[] args)
    {
        int exitCode = 0;
        ParameterTarget target = null;
        bool injectionAttempted = false;
        try
        {
            // JavaScriptSerializer and all numeric conversions then use invariant JSON.
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            string url = args.Length > 0 ? args[0] : "ws://127.0.0.1:8001";
            string savedToken = args.Length > 1 ? args[1] : null;
            Console.OutputEncoding = Encoding.UTF8;

            ws = new ClientWebSocket();
            ConnectWithDeadline(url).GetAwaiter().GetResult();
            Console.WriteLine("[runner] CONNECTED state=" + ws.State);

            bool authenticated = false;
            if (!string.IsNullOrEmpty(savedToken))
            {
                Console.WriteLine("[runner] STEP 0: AuthenticationRequest with saved token");
                string reason;
                authenticated = TryAuthenticate(savedToken, out reason);
                if (authenticated)
                    Console.WriteLine("[runner] STEP 0 OK: saved token is valid; no popup needed");
                else
                    Console.WriteLine("[runner] STEP 0: saved token rejected (" + reason + "); using popup flow");
            }

            if (!authenticated)
            {
                Console.WriteLine("[runner] STEP 1: AuthenticationTokenRequest (confirm the VTS popup)");
                Dictionary<string, object> tokenData = new Dictionary<string, object>();
                tokenData["pluginName"] = PluginName;
                tokenData["pluginDeveloper"] = PluginDeveloper;
                tokenData["pluginIcon"] = "";
                Dictionary<string, object> tokenResponse = RequestAsync(
                    "AuthenticationTokenRequest", tokenData, 180000).GetAwaiter().GetResult();
                string authToken = ExtractToken(tokenResponse);
                if (authToken == null) throw new InvalidDataException("AuthenticationTokenResponse has no authenticationToken");
                Console.WriteLine("[runner] STEP 1 OK: received token (length " + authToken.Length + ")");

                Console.WriteLine("[runner] STEP 2: AuthenticationRequest");
                Dictionary<string, object> authResponse = RequestAsync(
                    "AuthenticationRequest", AuthData(authToken), 15000).GetAwaiter().GetResult();
                string reason2;
                authenticated = ReadAuthenticated(authResponse, out reason2);
                if (!authenticated)
                    throw new InvalidOperationException("authenticated=false or missing true; reason=" + reason2);
                Console.WriteLine("[runner] STEP 2 OK: authenticated=true");
            }

            // These requests are part of the protocol test; an API error or a
            // malformed/timeout response is a failed test, not a successful exit.
            Console.WriteLine("[runner] STEP 3: APIStateRequest");
            RequestAsync("APIStateRequest", null, 10000).GetAwaiter().GetResult();
            Console.WriteLine("[runner] STEP 4: CurrentModelRequest");
            RequestAsync("CurrentModelRequest", null, 10000).GetAwaiter().GetResult();
            Console.WriteLine("[runner] STEP 5: Live2DParameterListRequest");
            RequestAsync("Live2DParameterListRequest", null, 10000).GetAwaiter().GetResult();
            Console.WriteLine("[runner] STEP 5.5: InputParameterListRequest");
            Dictionary<string, object> inputResponse = RequestAsync(
                "InputParameterListRequest", null, 10000).GetAwaiter().GetResult();
            target = FirstParamOf(inputResponse, "defaultParameters");
            if (target == null) target = FirstParamOf(inputResponse, "customParameters");
            if (target == null) throw new InvalidDataException("no numeric tracking parameter available for injection");
            Console.WriteLine("[runner] target=" + target.Name + " original=" +
                target.OriginalValue.ToString("R", CultureInfo.InvariantCulture));

            Console.WriteLine("[runner] STEP 6: InjectParameterDataRequest (" + target.Name + "=0, mode=set)");
            // Mark before sending: a timeout does not prove that VTS did not apply it.
            injectionAttempted = true;
            InjectAsync(target.Name, 0.0).GetAwaiter().GetResult();
            Thread.Sleep(500);
            Console.WriteLine("[runner] injection sent; original value will be restored in finally");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[runner] FAIL: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            // Restore the exact value read from InputParameterListRequest, including
            // when injection, a later request, or the socket itself failed.
            if (injectionAttempted && target != null)
            {
                if (ws == null)
                {
                    Console.Error.WriteLine("[runner] FAIL: cannot restore " + target.Name + "; socket is closed");
                    exitCode = 1;
                }
                else
                {
                    try
                    {
                        InjectAsync(target.Name, target.OriginalValue).GetAwaiter().GetResult();
                        Console.WriteLine("[runner] restored " + target.Name + "=" +
                            target.OriginalValue.ToString("R", CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("[runner] FAIL restore: " + ex.GetType().Name + ": " + ex.Message);
                        exitCode = 1;
                    }
                }
            }
            CloseSocket();
        }
        Console.WriteLine("[runner] DONE exit=" + exitCode);
        return exitCode;
    }

    static Dictionary<string, object> AuthData(string token)
    {
        Dictionary<string, object> data = new Dictionary<string, object>();
        data["pluginName"] = PluginName;
        data["pluginDeveloper"] = PluginDeveloper;
        data["authenticationToken"] = token;
        return data;
    }

    static bool TryAuthenticate(string token, out string reason)
    {
        try
        {
            Dictionary<string, object> response = RequestAsync(
                "AuthenticationRequest", AuthData(token), 10000).GetAwaiter().GetResult();
            return ReadAuthenticated(response, out reason);
        }
        catch (ApiException ex)
        {
            // A saved token may be rejected without making the whole run fail;
            // malformed responses, timeouts, and socket errors still propagate.
            reason = ex.Message;
            return false;
        }
    }

    static bool ReadAuthenticated(Dictionary<string, object> response, out string reason)
    {
        reason = null;
        object messageType;
        if (!response.TryGetValue("messageType", out messageType) ||
            !string.Equals(messageType as string, "AuthenticationResponse", StringComparison.Ordinal))
            throw new InvalidDataException("expected AuthenticationResponse");
        Dictionary<string, object> data = Data(response);
        object authenticated;
        if (!data.TryGetValue("authenticated", out authenticated) || !(authenticated is bool))
            throw new InvalidDataException("AuthenticationResponse has no boolean authenticated field");
        object reasonValue;
        if (data.TryGetValue("reason", out reasonValue) && reasonValue != null)
            reason = Convert.ToString(reasonValue, CultureInfo.InvariantCulture);
        return (bool)authenticated;
    }

    static string ExtractToken(Dictionary<string, object> response)
    {
        object messageType;
        if (!response.TryGetValue("messageType", out messageType) ||
            !string.Equals(messageType as string, "AuthenticationTokenResponse", StringComparison.Ordinal)) return null;
        Dictionary<string, object> data = Data(response);
        object token;
        if (!data.TryGetValue("authenticationToken", out token)) return null;
        string value = token as string;
        return string.IsNullOrEmpty(value) ? null : value;
    }

    static ParameterTarget FirstParamOf(Dictionary<string, object> response, string listField)
    {
        Dictionary<string, object> data = Data(response);
        object parameters;
        if (!data.TryGetValue(listField, out parameters)) return null;
        IList list = parameters as IList;
        if (list == null) return null;
        foreach (object item in list)
        {
            Dictionary<string, object> parameter = item as Dictionary<string, object>;
            if (parameter == null) continue;
            object nameValue, valueValue;
            if (!parameter.TryGetValue("name", out nameValue) || !parameter.TryGetValue("value", out valueValue)) continue;
            string name = nameValue as string;
            if (string.IsNullOrEmpty(name)) continue;
            try
            {
                double value = Convert.ToDouble(valueValue, CultureInfo.InvariantCulture);
                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                ParameterTarget target = new ParameterTarget();
                target.Name = name;
                target.OriginalValue = value;
                return target;
            }
            catch { /* try the next parameter */ }
        }
        return null;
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
        await RequestAsync("InjectParameterDataRequest", data, 10000).ConfigureAwait(false);
    }

    static async Task<Dictionary<string, object>> RequestAsync(string messageType, object data, int timeoutMs)
    {
        string requestId = NextId();
        Dictionary<string, object> envelope = new Dictionary<string, object>();
        envelope["apiName"] = ApiName;
        envelope["apiVersion"] = ApiVersion;
        envelope["messageType"] = messageType;
        envelope["requestID"] = requestId;
        if (data != null) envelope["data"] = data;
        // jss.Serialize plus invariant CurrentCulture covers strings, arrays, and
        // numeric parameter values without culture-dependent string concatenation.
        await SendWithDeadline(jss.Serialize(envelope)).ConfigureAwait(false);

        string text = await ReadUntilAsync(requestId, ExpectedResponseType(messageType), timeoutMs).ConfigureAwait(false);
        Dictionary<string, object> response = ParseObject(text);
        if (response == null) throw new InvalidDataException("response is not a JSON object");
        string error;
        if (IsApiError(response, out error)) throw new ApiException(error);
        return response;
    }

    static string NextId()
    {
        reqCounter++;
        return "kv-" + reqCounter.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    static string ExpectedResponseType(string requestType)
    {
        const string suffix = "Request";
        if (requestType.EndsWith(suffix, StringComparison.Ordinal))
            return requestType.Substring(0, requestType.Length - suffix.Length) + "Response";
        return requestType + "Response";
    }

    static async Task<string> ReadUntilAsync(string requestId, string expectedMessageType, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new TimeoutException("timeout waiting for requestID=" + requestId);
            string text;
            try
            {
                text = await ReceiveMessageWithDeadline(remaining).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Keep the pending receive for a possible finally-restore.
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
                PendingReceive = ws.ReceiveAsync(new ArraySegment<byte>(ReceiveBuffer), CancellationToken.None);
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
                throw new InvalidOperationException("server closed: " + r.CloseStatus + " " + r.CloseStatusDescription);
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
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Task send = ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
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
        try { return jss.Deserialize<Dictionary<string, object>>(text); }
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
        ClientWebSocket socket = ws;
        ws = null;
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
        ClientWebSocket socket = ws;
        ws = null;
        if (socket == null) return;
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                Task close = socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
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

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hex.Core;

internal sealed partial class HexLinkSession
{
    private async Task Dispatch()
    {
        try
        {
            await foreach (Notice notice in notices.Reader.ReadAllAsync(closing.Token))
            {
                try
                {
                    if (notice.Answer is { } answer)
                        CompleteAnswer(answer, notice.Message);
                    else if (ToldAsync is { } told)
                        await told(notice.Method!, notice.Message);
                    else
                        Told?.Invoke(notice.Method!, notice.Message);
                }
                catch (Exception e)
                {
                    if (notice.Answer is { } answer)
                        answer.TrySetException(new HexLinkException(HexLinkErrors.INVALID_REQUEST, "The Link reply could not be read."));
                    AuditFault(notice.Method ?? "reply", e);
                }
                finally
                {
                    Interlocked.Add(ref noticeBytes, -notice.Bytes);
                    if (noticeSpace.CurrentCount == 0)
                        noticeSpace.Release();
                }
            }
        }
        catch (OperationCanceledException) when (IsClosed)
        {
        }
        finally
        {
            while (notices.Reader.TryRead(out _))
            {
            }
        }
    }

    private void AuditFault(string operation, Exception error) => Connection.ReportFault(operation, error);

    // A line taken apart, nothing in it ever let throw out of here: it's the other machine's, whatever it says
    private async ValueTask Received(ReadOnlyMemory<byte> line)
    {
        if (line.Span.Trim((byte)' ').Trim((byte)'\r').IsEmpty)
            return;

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line.Span);
        }
        catch (JsonException)
        {
            await Reply(Error(null, HexLinkErrors.PARSE_ERROR, "That isn't JSON.", null));
            return;
        }

        if (parsed is not JsonObject message)
        {
            await Reply(Error(null, HexLinkErrors.INVALID_REQUEST, "A link speaks a JSON-RPC message a line, one at a time.", null));
            return;
        }

        try
        {
            JsonNode? id = message["id"];
            if (!message.ContainsKey("method"))
            {
                if (id is not null && (message.ContainsKey("result") || message.ContainsKey("error")))
                    await Answered(id, message, line.Length);
                return;
            }

            string? method = HexLinkData.String(message, "method", 200);
            if (method is null)
            {
                if (id is not null)
                    await Reply(Error(IsValidId(id) ? id : null, HexLinkErrors.INVALID_REQUEST, "A request's method is a string.", null));
                return;
            }

            JsonObject parameters = message["params"] as JsonObject ?? [];
            if (id is null && method == BYE)
            {
                // Read here, not in the queue: the close that follows it may stop the queue before it is taken
                Volatile.Write(ref byeHeard, 1);
                return;
            }

            if (id is null)
            {
                await ReceiveNotice(method, parameters, line.Length);
                return;
            }

            if (!IsValidId(id))
            {
                await Reply(Error(null, HexLinkErrors.INVALID_REQUEST, "A request's id is a number or a short string.", null));
                return;
            }

            if (method == "link/ping")
            {
                if (Admitted(priority: true))
                    await Reply(McpProtocol.Result(id, new JsonObject()), urgent: true);
                return;
            }

            if (!Admitted())
            {
                await Reply(Error(id, HexLinkErrors.BUSY, $"Too many requests, a link takes {MOST_REQUESTS} a second.", null));
                return;
            }

            if (!handlers.Wait(0))
            {
                await Reply(Error(id, HexLinkErrors.BUSY, "The link is already handling too many requests.", null));
                return;
            }

            int bytes = line.Length;
            if (Interlocked.Add(ref requestBytes, bytes) > 2 * MOST_LINE)
            {
                ReleaseRequest(bytes);
                await Reply(Error(id, HexLinkErrors.BUSY, "The link already has too much request data to process.", null));
                return;
            }

            IncomingBulk? reserved = null;
            try
            {
                if (method == "link/bulk/open")
                    reserved = ReserveIncoming(parameters, bytes);
            }
            catch (HexLinkException e)
            {
                ReleaseRequest(bytes);
                await Reply(Error(id, e.Code, e.Message, e.Detail));
                return;
            }
            catch
            {
                ReleaseRequest(bytes);
                throw;
            }

            _ = Task.Run(async () =>
            {
                try { await Answer(id, method, parameters, reserved); }
                finally { ReleaseRequest(bytes); }
            });
        }
        catch (Exception e) when (!IsClosed)
        {
            AuditFault("receive", e);
        }
    }

    // Only a number or a short string is an id, checked without allocating for ordinary integer or string ids
    private static bool IsValidId(JsonNode id)
    {
        if (id is not JsonValue value)
            return false;
        return value.GetValueKind() switch
        {
            JsonValueKind.Number => value.TryGetValue(out long _) || id.ToJsonString().Length <= 100,
            JsonValueKind.String => value.TryGetValue(out string? text) && text.Length <= 100,
            _ => false
        };
    }

    private void ReleaseRequest(int bytes)
    {
        Interlocked.Add(ref requestBytes, -bytes);
        handlers.Release();
    }

    private ValueTask Reply(JsonObject message, bool urgent = false) =>
        QueueJson(urgent ? control : replies, new Outgoing(message), closing.Token);

    private async ValueTask ReceiveNotice(string method, JsonObject parameters, int bytes)
    {
        bool legacy = IsLegacyStreamNotice(method);
        while (!AdmitNotice(legacy))
        {
            int wait = (int)Math.Clamp((rateSecond + 1) * 1000 - Environment.TickCount64, 1, 1000);
            await Task.Delay(wait, closing.Token);
        }

        await DispatchInOrder(new Notice(method, parameters, bytes));
    }

    // Only the reader inserts into this FIFO. Waiting stops socket reads, so correctly framed bursts exert
    // backpressure rather than drop messages or close the link. One parsed frame may be waiting outside the queue.
    private async ValueTask DispatchInOrder(Notice notice)
    {
        int available = 2 * MOST_LINE - notice.Bytes;
        if (Volatile.Read(ref noticeBytes) <= available)
        {
            Interlocked.Add(ref noticeBytes, notice.Bytes);
            if (notices.Writer.TryWrite(notice))
                return;
            Interlocked.Add(ref noticeBytes, -notice.Bytes);
        }

        Volatile.Write(ref receivingBackpressure, 1);
        try
        {
            while (Volatile.Read(ref noticeBytes) > available)
                await noticeSpace.WaitAsync(closing.Token);

            Interlocked.Add(ref noticeBytes, notice.Bytes);
            try
            {
                await notices.Writer.WriteAsync(notice, closing.Token);
            }
            catch
            {
                Interlocked.Add(ref noticeBytes, -notice.Bytes);
                throw;
            }
        }
        finally
        {
            Volatile.Write(ref heard, Environment.TickCount64);
            Volatile.Write(ref receivingBackpressure, 0);
        }
    }

    // Only the reader uses these counters. Requests and notifications have independent quotas.
    private void RefreshAdmission()
    {
        long second = Environment.TickCount64 / 1000;
        if (second == rateSecond)
            return;
        rateSecond = second;
        rateCount = 0;
        noticeCount = 0;
        legacyNoticeCount = 0;
        controlCount = 0;
    }

    private bool Admitted(bool priority = false)
    {
        RefreshAdmission();
        return priority ? ++controlCount <= 32 : ++rateCount <= MOST_REQUESTS;
    }

    private bool AdmitNotice(bool legacy)
    {
        RefreshAdmission();
        return legacy ? ++legacyNoticeCount <= 1024 : ++noticeCount <= MOST_REQUESTS;
    }

    private async Task Answer(JsonNode id, string method, JsonObject parameters, IncomingBulk? reserved)
    {
        JsonObject answer;
        try
        {
            JsonNode? result;
            if (reserved is not null)
                result = await reserved.Open(parameters["metadata"] as JsonObject ?? []);
            else if (method == "link/bulk/complete")
                result = await FinishIncoming(parameters);
            else if (Requested is { } requested)
                result = await requested(method, parameters, closing.Token);
            else
                throw new HexLinkException(HexLinkErrors.METHOD_NOT_FOUND, $"This end answers no {method}.");
            answer = McpProtocol.Result(id, result);
        }
        catch (HexLinkException e)
        {
            answer = Error(id, e.Code, e.Message, e.Detail);
        }
        catch (OperationCanceledException) when (IsClosed)
        {
            return;
        }
        catch (Exception e)
        {
            AuditFault(method, e);
            answer = Error(id, HexLinkErrors.INTERNAL_ERROR, e.Message, null);
        }

        try
        {
            if (!await SendAsync(answer, IsControl(method), closing.Token))
                await Reply(Error(id, HexLinkErrors.TOO_BIG, $"The answer to {method} is too big to send over a link.", null));
        }
        catch (Exception) when (IsClosed)
        {
        }
    }

    // An answer to one of ours, the asker let go with it, one to nothing we asked dropped
    private async ValueTask Answered(JsonNode id, JsonObject message, int bytes)
    {
        if (id.GetValueKind() != JsonValueKind.Number || !id.AsValue().TryGetValue(out long number) ||
            !asked.TryGetValue(number, out PendingAsk waiting))
            return;

        // RPCs such as sync/flush promise that earlier notifications have already been handled on return.
        // Control replies can proceed while a notification handler is waiting on disk or other work.
        if (!waiting.Priority && Volatile.Read(ref noticeBytes) != 0)
            await DispatchInOrder(new Notice(null, message, bytes, waiting.Answer));
        else
            CompleteAnswer(waiting.Answer, message);
    }

    private static void CompleteAnswer(TaskCompletionSource<JsonNode?> waiting, JsonObject message)
    {
        if (message.TryGetPropertyValue("error", out JsonNode? errorNode))
        {
            if (errorNode is JsonObject error)
            {
                int code = error["code"] is JsonValue said && said.TryGetValue(out int got) ? got : HexLinkErrors.INTERNAL_ERROR;
                waiting.TrySetException(new HexLinkException(code, HexLinkData.String(error, "message", 2000) ?? "It went wrong over there.", error["data"]?.DeepClone()));
            }
            else
            {
                waiting.TrySetException(new HexLinkException(HexLinkErrors.INVALID_REQUEST, "The Link error reply could not be read."));
            }
            return;
        }

        if (!message.ContainsKey("result"))
        {
            waiting.TrySetException(new HexLinkException(HexLinkErrors.INVALID_REQUEST, "The Link reply is missing a result."));
            return;
        }

        // Taken out of the message, so it belongs to whoever has it now
        JsonNode? result = message["result"];
        message.Remove("result");
        waiting.TrySetResult(result);
    }

    private static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data)
    {
        JsonObject error = McpProtocol.Error(id, code, message);
        if (data is not null)
            ((JsonObject)error["error"]!)["data"] = data.DeepClone();
        return error;
    }
}

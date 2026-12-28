using System.Collections.Concurrent;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>
/// Asks a kiosk for something it keeps on its disk and waits for the answer, which comes back as a
/// hub call of its own (see <see cref="ClientHubMethods.RequestKioskHistory"/>). Doesn't check who is
/// asking: the service that calls it does.
/// </summary>
public interface IKioskHistoryExchange
{
    Task<Result<KioskHistoryReplyDTO>> AskAsync(Guid clientId, string connectionId, KioskHistoryRequestDTO request);

    /// <summary>
    /// Takes an answer. <paramref name="clientId"/> is the kiosk the connection belongs to, so one kiosk
    /// can't answer for another. False when nobody is waiting for it.
    /// </summary>
    bool Answer(Guid clientId, KioskHistoryReplyDTO reply);
}

/// <inheritdoc cref="IKioskHistoryExchange"/>
public class KioskHistoryExchange(IHubContext<SignalRControlHub> hubContext, ILogger<KioskHistoryExchange> logger) : IKioskHistoryExchange
{
    /// <summary>Covers a frozen kiosk.</summary>
    public TimeSpan AcceptTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Covers one that's looking. It gives up after 10 itself.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(25);

    private const string NoAnswer = "The kiosk didn't answer in time. Try a shorter time range, or restart it if it's frozen.";

    private readonly ConcurrentDictionary<Guid, (Guid ClientId, TaskCompletionSource<KioskHistoryReplyDTO> Answer)> _waiting = new();

    public async Task<Result<KioskHistoryReplyDTO>> AskAsync(Guid clientId, string connectionId, KioskHistoryRequestDTO request)
    {
        TaskCompletionSource<KioskHistoryReplyDTO> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        request.RequestId = Guid.NewGuid();
        _waiting[request.RequestId] = (clientId, answer);

        using CancellationTokenSource timeout = new(AcceptTimeout);

        try
        {
            if (!await hubContext.Clients.Client(connectionId).InvokeAsync<bool>(ClientHubMethods.RequestKioskHistory, request, timeout.Token))
            {
                return Result<KioskHistoryReplyDTO>.Fail("The kiosk is still answering the last question. Try again in a few seconds.");
            }

            KioskHistoryReplyDTO reply = await answer.Task.WaitAsync(AnswerTimeout);

            return string.IsNullOrEmpty(reply.Error) ? Result<KioskHistoryReplyDTO>.Ok(reply) : Result<KioskHistoryReplyDTO>.Fail(reply.Error);
        }
        catch (Exception ex) when (ex is TimeoutException || timeout.EndedKioskCall(ex))
        {
            logger.LogWarning("Kiosk {ClientId} didn't answer a question about what it keeps in time", clientId);
            return Result<KioskHistoryReplyDTO>.Fail(NoAnswer);
        }
        catch (IOException ex)
        {
            logger.LogWarning("Kiosk {ClientId} disconnected while it was being asked about what it keeps: {Error}", clientId, ex.Message);
            return Result<KioskHistoryReplyDTO>.Fail("The kiosk has just disconnected. Try again when it's back.");
        }
        catch (HubException ex)
        {
            // It has no handler: a kiosk app from before 1.0.57.
            logger.LogWarning("Kiosk {ClientId} couldn't be asked about what it keeps: {Error}", clientId, ex.Message);
            return Result<KioskHistoryReplyDTO>.Fail("This kiosk's app is too old to look back. It needs version 1.0.57 or newer: update it and try again.");
        }
        finally
        {
            _waiting.TryRemove(request.RequestId, out _);
        }
    }

    public bool Answer(Guid clientId, KioskHistoryReplyDTO reply) =>
        _waiting.TryGetValue(reply.RequestId, out (Guid ClientId, TaskCompletionSource<KioskHistoryReplyDTO> Answer) asked)
        && asked.ClientId == clientId
        && asked.Answer.TrySetResult(reply);
}

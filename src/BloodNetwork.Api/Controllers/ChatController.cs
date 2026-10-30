using System.ComponentModel.DataAnnotations;
using BloodNetwork.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BloodNetwork.Api.Controllers;

[ApiController]
[Route("api/chat")]
public class ChatController : ControllerBase
{
    private readonly IAiChatService _chatService;

    public ChatController(IAiChatService chatService)
    {
        _chatService = chatService;
    }

    // Every call spends paid LLM quota, so it requires a signed-in user. The rate limiter then
    // keys on the JWT user id, which - unlike a client IP behind a proxy list that trusts
    // everything - can't be rotated by spoofing X-Forwarded-For.
    private const int MaxHistoryMessages = 10;
    private const int MaxHistoryMessageLength = 1000;

    [HttpPost]
    [Authorize]
    [EnableRateLimiting("chat")]
    [ProducesResponseType(typeof(ChatResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Chat([FromBody] ChatRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { message = "Message is required." });

        // History is client-supplied: bound its size so a crafted request can't inflate the
        // prompt (and the bill), and only ever pass user/assistant roles through.
        var history = request.History?
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .TakeLast(MaxHistoryMessages)
            .Select(m => new ChatMessage
            {
                Role = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user",
                Content = m.Content.Length > MaxHistoryMessageLength ? m.Content[..MaxHistoryMessageLength] : m.Content
            })
            .ToList();

        var reply = await _chatService.ChatAsync(request.Message.Trim(), history);
        return Ok(new ChatResponse { Reply = reply });
    }
}

public class ChatRequest
{
    [Required]
    [MaxLength(1000)]
    public string Message { get; set; } = string.Empty;
    public List<ChatMessage>? History { get; set; }
}

public class ChatResponse
{
    public string Reply { get; set; } = string.Empty;
}

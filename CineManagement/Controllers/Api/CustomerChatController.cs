using System.Security.Claims;
using CineManagement.Modules.CustomerSupport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CineManagement.Controllers.Api;

[ApiController]
[Route("api/chat")]
[AllowAnonymous]
public sealed class CustomerChatController : ControllerBase
{
    private readonly CustomerSupportService _chatService;
    private readonly OllamaIntentClient _ollama;
    private readonly ChatCapacity _capacity;

    public CustomerChatController(
        CustomerSupportService chatService,
        OllamaIntentClient ollama,
        ChatCapacity capacity)
    {
        _chatService = chatService;
        _ollama = ollama;
        _capacity = capacity;
    }

    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken cancellationToken)
    {
        var (ok, model, error) = await _ollama.CheckHealthAsync(cancellationToken);
        return Ok(new
        {
            ollamaConnected = ok,
            model,
            error
        });
    }

    [HttpPost]
    [EnableRateLimiting("customer-chat")]
    public async Task<IActionResult> PostMessage([FromBody] ChatRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var entered = await _capacity.Slots.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        if (!entered)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Trợ lý đang bận xử lý yêu cầu khác. Bạn vui lòng thử lại sau vài giây nhé."
            });
        }

        try
        {
            // Luôn lấy userId & userName từ phiên đăng nhập (không tin tưởng ID từ client gửi lên)
            var isAuthenticated = User.Identity?.IsAuthenticated == true;
            var userId = isAuthenticated ? User.FindFirstValue(ClaimTypes.NameIdentifier) : null;
            var userName = isAuthenticated ? User.Identity?.Name : null;

            var result = await _chatService.HandleMessageAsync(request, userId, userName, cancellationToken);
            return Ok(result);
        }
        finally
        {
            _capacity.Slots.Release();
        }
    }
}

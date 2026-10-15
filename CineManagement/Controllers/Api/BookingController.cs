using System.Security.Claims;
using CineManagement.DTOs;
using CineManagement.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CineManagement.Controllers.Api;

[ApiController]
[Route("api/bookings")]
public sealed class BookingApiController : ControllerBase
{
    private readonly IBookingService _bookingService;
    private readonly ILogger<BookingApiController> _logger;

    public BookingApiController(
        IBookingService bookingService,
        ILogger<BookingApiController> logger)
    {
        _bookingService = bookingService;
        _logger = logger;
    }

    [HttpGet("showtimes/{id:int}/seats")]
    [ProducesResponseType(typeof(SeatMapDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSeatMap(int id, CancellationToken cancellationToken)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var result = await _bookingService.GetSeatMapAsync(id, userId, cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    [Authorize]
    [HttpPost("hold-seat")]
    [ProducesResponseType(typeof(HoldSeatResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(HoldSeatResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> HoldSeat(
        [FromBody] HoldSeatRequestDto request,
        CancellationToken cancellationToken)
    {
        var result = await _bookingService.HoldSeatAsync(GetUserId(), request, cancellationToken);
        return result.Success ? Ok(result) : Conflict(result);
    }

    [Authorize]
    [HttpPost("calculate-price")]
    [ProducesResponseType(typeof(BookingResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CalculatePrice(
        [FromBody] BookingRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _bookingService.CalculateTotalAmountAsync(
                request, GetUserId(), cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [Authorize]
    [HttpPost("checkout")]
    [ProducesResponseType(typeof(BookingResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Checkout(
        [FromBody] BookingRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _bookingService.CreateBookingAsync(
                GetUserId(), request, cancellationToken);

            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (InvalidOperationException ex)
        {
            // A hold timeout, an already-sold seat, or exhausted voucher usage
            // is a conflict with current server state, not a malformed request.
            return Conflict(new { message = ex.Message });
        }
    }

    private string GetUserId()
        => User.FindFirstValue(ClaimTypes.NameIdentifier)
           ?? throw new UnauthorizedAccessException("Không thể xác định người dùng từ token.");
}

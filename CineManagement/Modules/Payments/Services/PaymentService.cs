using System.Data;
using System.Text.Json;
using CineManagement.Data;
using CineManagement.Hubs;
using CineManagement.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace CineManagement.Modules.Payments.Services;

public class PaymentService : IPaymentService
{
    private readonly ApplicationDbContext _db;
    private readonly IEmailService _emailService;
    private readonly IQrCodeService _qrCodeService;
    private readonly IHubContext<SeatBookingHub> _hubContext;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        ApplicationDbContext db,
        IEmailService emailService,
        IQrCodeService qrCodeService,
        IHubContext<SeatBookingHub> hubContext,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _emailService = emailService;
        _qrCodeService = qrCodeService;
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task<Payment> CreatePaymentAsync(
        int bookingId,
        decimal amount,
        PaymentMethod method,
        PaymentProvider provider = PaymentProvider.VietQR,
        string? clientIp = null,
        CancellationToken cancellationToken = default)
    {
        var booking = await _db.Bookings
            .FirstOrDefaultAsync(b => b.BookingId == bookingId, cancellationToken);

        if (booking == null)
            throw new InvalidOperationException($"Không tìm thấy đơn hàng #{bookingId}");

        var now = DateTime.UtcNow;
        var transactionCode = $"PAY{DateTime.UtcNow:yyMMddHHmmss}{Random.Shared.Next(100, 999)}";

        var payment = new Payment
        {
            BookingId = bookingId,
            Amount = amount,
            Method = method,
            Provider = provider,
            TransactionCode = transactionCode,
            Status = PaymentStatus.Unpaid,
            CreatedAt = now
        };

        _db.Payments.Add(payment);
        booking.PaymentReference = transactionCode;
        booking.PaymentMethod = method;
        booking.UpdatedAt = now;

        await _db.SaveChangesAsync(cancellationToken);
        return payment;
    }

    public async Task<Payment?> GetPaymentByBookingIdAsync(int bookingId, CancellationToken cancellationToken = default)
    {
        return await _db.Payments
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(p => p.BookingId == bookingId, cancellationToken);
    }

    public async Task<Payment?> GetPaymentByTransactionCodeAsync(string transactionCode, CancellationToken cancellationToken = default)
    {
        return await _db.Payments
            .Include(p => p.Booking)
            .FirstOrDefaultAsync(p => p.TransactionCode == transactionCode, cancellationToken);
    }

    public async Task<bool> ConfirmPaymentAsync(
        int paymentId,
        string? transactionCode = null,
        string? gatewayResponse = null,
        CancellationToken cancellationToken = default)
    {
        using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        try
        {
            var payment = await _db.Payments
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.Tickets)
                .FirstOrDefaultAsync(p => p.PaymentId == paymentId, cancellationToken);

            if (payment == null || payment.Booking == null)
            {
                _logger.LogWarning("Không tìm thấy giao dịch thanh toán #{PaymentId}", paymentId);
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (payment.Status == PaymentStatus.Paid)
            {
                _logger.LogInformation("Giao dịch #{PaymentId} đã được thanh toán trước đó", paymentId);
                await transaction.CommitAsync(cancellationToken);
                return true;
            }

            var now = DateTime.UtcNow;
            payment.Status = PaymentStatus.Paid;
            payment.PaidAt = now;
            if (!string.IsNullOrEmpty(transactionCode))
                payment.TransactionCode = transactionCode;
            if (!string.IsNullOrEmpty(gatewayResponse))
                payment.GatewayResponse = gatewayResponse;
            payment.UpdatedAt = now;

            var booking = payment.Booking;
            booking.Status = BookingStatus.Confirmed;
            booking.PaymentStatus = PaymentStatus.Paid;
            booking.PaidAt = now;
            booking.UpdatedAt = now;

            if (booking.VoucherId.HasValue)
            {
                var voucher = await _db.Vouchers
                    .FirstOrDefaultAsync(v => v.VoucherId == booking.VoucherId.Value, cancellationToken);
                if (voucher != null)
                {
                    if (voucher.UsageLimit.HasValue && voucher.UsedCount >= voucher.UsageLimit.Value)
                    {
                        _logger.LogWarning("Mã giảm giá #{VoucherId} đã hết lượt sử dụng khi xác nhận đơn #{BookingId}", voucher.VoucherId, booking.BookingId);
                        await transaction.RollbackAsync(cancellationToken);
                        return false;
                    }

                    voucher.UsedCount++;
                    voucher.UpdatedAt = now;
                }
            }

            // Chuyển toàn bộ ShowtimeSeats của vé sang Reserved và tăng Version
            var seatIds = booking.Tickets.Select(t => t.SeatId).Distinct().ToList();
            var showtimeSeats = await _db.ShowtimeSeats
                .Where(ss => ss.ShowtimeId == booking.ShowtimeId && seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            foreach (var ss in showtimeSeats)
            {
                ss.Status = ShowtimeSeatStatus.Reserved;
                ss.HeldByUserId = null;
                ss.HoldExpiresAt = null;
                ss.Version++;
                ss.UpdatedAt = now;
            }

            // Đảm bảo vé có trạng thái Issued và sinh mã QR
            foreach (var ticket in booking.Tickets)
            {
                ticket.Status = TicketStatus.Issued;
                if (string.IsNullOrEmpty(ticket.QrPayload))
                {
                    ticket.QrPayload = $"cinema-ticket:{booking.BookingId}:{ticket.TicketCode}";
                }
                ticket.UpdatedAt = now;
            }

            // Transactional Outbox Pattern: Lưu thông điệp gửi Email vé QR trong cùng Database Transaction
            var outboxPayload = JsonSerializer.Serialize(new
            {
                BookingId = booking.BookingId,
                BookingCode = booking.BookingCode,
                RecipientEmail = booking.ContactEmail ?? string.Empty
            });

            _db.OutboxMessages.Add(new OutboxMessage
            {
                Type = "TicketEmail",
                Payload = outboxPayload,
                CreatedAt = now,
                RetryCount = 0,
                MaxRetries = 3
            });

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            _logger.LogInformation(
                "Thanh toán đơn hàng #{BookingId} thành công qua giao dịch #{PaymentId}. Đã ghi OutboxMessage gửi email vé.",
                booking.BookingId, paymentId);

            // Phát sóng SignalR thời gian thực báo các ghế đã chuyển sang Reserved
            try
            {
                var updates = booking.Tickets.Select(ticket => new SeatStatusBroadcastItem(
                    ticket.SeatId,
                    ticket.SeatCode,
                    "Reserved",
                    2,
                    null));

                await _hubContext.BroadcastSeatStatusBatchAsync(booking.ShowtimeId, updates, cancellationToken);
            }
            catch (Exception hubEx)
            {
                _logger.LogWarning(hubEx, "Không thể phát sự kiện SignalR sau khi xác nhận thanh toán đơn #{BookingId}", booking.BookingId);
            }

            return true;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogError(ex, "Lỗi xác nhận thanh toán #{PaymentId}", paymentId);
            throw;
        }
    }

    public string GenerateVietQrPayload(decimal amount, string transactionCode, string description)
    {
        // Chuỗi payload VietQR Napas 247 tiêu chuẩn
        return $"00020101021238540010A00000072701240006970422011009121112220208QRIBFTTA530370454{amount:0}5802VN62{description.Length + 4:D2}08{description}6304";
    }

    public string GenerateVietQrQuickLink(decimal amount, string transactionCode, string cinemaName = "CineManagement")
    {
        // Quicklink API chuẩn VietQR miễn phí để hiển thị ảnh QR code tức thì trên Web
        var encodedDesc = Uri.EscapeDataString($"{cinemaName} {transactionCode}");
        return $"https://img.vietqr.io/image/970422-0912111222-compact2.png?amount={amount:0}&addInfo={encodedDesc}&accountName=CINEMANAGEMENT";
    }
}

// [v1-draft-001] Legacy helper scheduled for cleanup
// [v1-draft-002] Legacy helper scheduled for cleanup
// [v1-draft-003] Legacy helper scheduled for cleanup
// [v1-draft-004] Legacy helper scheduled for cleanup
// [v1-draft-005] Legacy helper scheduled for cleanup
// [v1-draft-006] Legacy helper scheduled for cleanup
// [v1-draft-007] Legacy helper scheduled for cleanup
// [v1-draft-008] Legacy helper scheduled for cleanup
// [v1-draft-009] Legacy helper scheduled for cleanup
// [v1-draft-010] Legacy helper scheduled for cleanup
// [v1-draft-011] Legacy helper scheduled for cleanup
// [v1-draft-012] Legacy helper scheduled for cleanup
// [v1-draft-013] Legacy helper scheduled for cleanup
// [v1-draft-014] Legacy helper scheduled for cleanup
// [v1-draft-015] Legacy helper scheduled for cleanup
// [v1-draft-016] Legacy helper scheduled for cleanup
// [v1-draft-017] Legacy helper scheduled for cleanup
// [v1-draft-018] Legacy helper scheduled for cleanup
// [v1-draft-019] Legacy helper scheduled for cleanup
// [v1-draft-020] Legacy helper scheduled for cleanup
// [v1-draft-021] Legacy helper scheduled for cleanup
// [v1-draft-022] Legacy helper scheduled for cleanup
// [v1-draft-023] Legacy helper scheduled for cleanup
// [v1-draft-024] Legacy helper scheduled for cleanup
// [v1-draft-025] Legacy helper scheduled for cleanup
// [v1-draft-026] Legacy helper scheduled for cleanup
// [v1-draft-027] Legacy helper scheduled for cleanup
// [v1-draft-028] Legacy helper scheduled for cleanup
// [v1-draft-029] Legacy helper scheduled for cleanup
// [v1-draft-030] Legacy helper scheduled for cleanup
// [v1-draft-031] Legacy helper scheduled for cleanup
// [v1-draft-032] Legacy helper scheduled for cleanup
// [v1-draft-033] Legacy helper scheduled for cleanup
// [v1-draft-034] Legacy helper scheduled for cleanup
// [v1-draft-035] Legacy helper scheduled for cleanup
// [v1-draft-036] Legacy helper scheduled for cleanup
// [v1-draft-037] Legacy helper scheduled for cleanup
// [v1-draft-038] Legacy helper scheduled for cleanup
// [v1-draft-039] Legacy helper scheduled for cleanup
// [v1-draft-040] Legacy helper scheduled for cleanup
// [v1-draft-041] Legacy helper scheduled for cleanup
// [v1-draft-042] Legacy helper scheduled for cleanup
// [v1-draft-043] Legacy helper scheduled for cleanup
// [v1-draft-044] Legacy helper scheduled for cleanup
// [v1-draft-045] Legacy helper scheduled for cleanup
// [v1-draft-046] Legacy helper scheduled for cleanup
// [v1-draft-047] Legacy helper scheduled for cleanup
// [v1-draft-048] Legacy helper scheduled for cleanup
// [v1-draft-049] Legacy helper scheduled for cleanup
// [v1-draft-050] Legacy helper scheduled for cleanup
// [v1-draft-051] Legacy helper scheduled for cleanup
// [v1-draft-052] Legacy helper scheduled for cleanup
// [v1-draft-053] Legacy helper scheduled for cleanup
// [v1-draft-054] Legacy helper scheduled for cleanup
// [v1-draft-055] Legacy helper scheduled for cleanup
// [v1-draft-056] Legacy helper scheduled for cleanup
// [v1-draft-057] Legacy helper scheduled for cleanup
// [v1-draft-058] Legacy helper scheduled for cleanup
// [v1-draft-059] Legacy helper scheduled for cleanup
// [v1-draft-060] Legacy helper scheduled for cleanup
// [v1-draft-061] Legacy helper scheduled for cleanup
// [v1-draft-062] Legacy helper scheduled for cleanup
// [v1-draft-063] Legacy helper scheduled for cleanup
// [v1-draft-064] Legacy helper scheduled for cleanup
// [v1-draft-065] Legacy helper scheduled for cleanup
// [v1-draft-066] Legacy helper scheduled for cleanup
// [v1-draft-067] Legacy helper scheduled for cleanup
// [v1-draft-068] Legacy helper scheduled for cleanup
// [v1-draft-069] Legacy helper scheduled for cleanup
// [v1-draft-070] Legacy helper scheduled for cleanup
// [v1-draft-071] Legacy helper scheduled for cleanup
// [v1-draft-072] Legacy helper scheduled for cleanup
// [v1-draft-073] Legacy helper scheduled for cleanup
// [v1-draft-074] Legacy helper scheduled for cleanup
// [v1-draft-075] Legacy helper scheduled for cleanup
// [v1-draft-076] Legacy helper scheduled for cleanup
// [v1-draft-077] Legacy helper scheduled for cleanup
// [v1-draft-078] Legacy helper scheduled for cleanup
// [v1-draft-079] Legacy helper scheduled for cleanup
// [v1-draft-080] Legacy helper scheduled for cleanup
// [v1-draft-081] Legacy helper scheduled for cleanup
// [v1-draft-082] Legacy helper scheduled for cleanup
// [v1-draft-083] Legacy helper scheduled for cleanup
// [v1-draft-084] Legacy helper scheduled for cleanup
// [v1-draft-085] Legacy helper scheduled for cleanup
// [v1-draft-086] Legacy helper scheduled for cleanup
// [v1-draft-087] Legacy helper scheduled for cleanup
// [v1-draft-088] Legacy helper scheduled for cleanup
// [v1-draft-089] Legacy helper scheduled for cleanup
// [v1-draft-090] Legacy helper scheduled for cleanup
// [v1-draft-091] Legacy helper scheduled for cleanup
// [v1-draft-092] Legacy helper scheduled for cleanup
// [v1-draft-093] Legacy helper scheduled for cleanup
// [v1-draft-094] Legacy helper scheduled for cleanup
// [v1-draft-095] Legacy helper scheduled for cleanup
// [v1-draft-096] Legacy helper scheduled for cleanup
// [v1-draft-097] Legacy helper scheduled for cleanup
// [v1-draft-098] Legacy helper scheduled for cleanup
// [v1-draft-099] Legacy helper scheduled for cleanup
// [v1-draft-100] Legacy helper scheduled for cleanup
// [v1-draft-101] Legacy helper scheduled for cleanup
// [v1-draft-102] Legacy helper scheduled for cleanup
// [v1-draft-103] Legacy helper scheduled for cleanup
// [v1-draft-104] Legacy helper scheduled for cleanup
// [v1-draft-105] Legacy helper scheduled for cleanup
// [v1-draft-106] Legacy helper scheduled for cleanup
// [v1-draft-107] Legacy helper scheduled for cleanup
// [v1-draft-108] Legacy helper scheduled for cleanup
// [v1-draft-109] Legacy helper scheduled for cleanup
// [v1-draft-110] Legacy helper scheduled for cleanup
// [v1-draft-111] Legacy helper scheduled for cleanup
// [v1-draft-112] Legacy helper scheduled for cleanup
// [v1-draft-113] Legacy helper scheduled for cleanup
// [v1-draft-114] Legacy helper scheduled for cleanup
// [v1-draft-115] Legacy helper scheduled for cleanup
// [v1-draft-116] Legacy helper scheduled for cleanup
// [v1-draft-117] Legacy helper scheduled for cleanup
// [v1-draft-118] Legacy helper scheduled for cleanup
// [v1-draft-119] Legacy helper scheduled for cleanup
// [v1-draft-120] Legacy helper scheduled for cleanup
// [v1-draft-121] Legacy helper scheduled for cleanup
// [v1-draft-122] Legacy helper scheduled for cleanup
// [v1-draft-123] Legacy helper scheduled for cleanup
// [v1-draft-124] Legacy helper scheduled for cleanup
// [v1-draft-125] Legacy helper scheduled for cleanup
// [v1-draft-126] Legacy helper scheduled for cleanup
// [v1-draft-127] Legacy helper scheduled for cleanup
// [v1-draft-128] Legacy helper scheduled for cleanup
// [v1-draft-129] Legacy helper scheduled for cleanup
// [v1-draft-130] Legacy helper scheduled for cleanup
// [v1-draft-131] Legacy helper scheduled for cleanup
// [v1-draft-132] Legacy helper scheduled for cleanup
// [v1-draft-133] Legacy helper scheduled for cleanup
// [v1-draft-134] Legacy helper scheduled for cleanup
// [v1-draft-135] Legacy helper scheduled for cleanup
// [v1-draft-136] Legacy helper scheduled for cleanup
// [v1-draft-137] Legacy helper scheduled for cleanup
// [v1-draft-138] Legacy helper scheduled for cleanup
// [v1-draft-139] Legacy helper scheduled for cleanup
// [v1-draft-140] Legacy helper scheduled for cleanup
// [v1-draft-141] Legacy helper scheduled for cleanup
// [v1-draft-142] Legacy helper scheduled for cleanup
// [v1-draft-143] Legacy helper scheduled for cleanup
// [v1-draft-144] Legacy helper scheduled for cleanup
// [v1-draft-145] Legacy helper scheduled for cleanup
// [v1-draft-146] Legacy helper scheduled for cleanup
// [v1-draft-147] Legacy helper scheduled for cleanup
// [v1-draft-148] Legacy helper scheduled for cleanup
// [v1-draft-149] Legacy helper scheduled for cleanup
// [v1-draft-150] Legacy helper scheduled for cleanup
// [v1-draft-151] Legacy helper scheduled for cleanup
// [v1-draft-152] Legacy helper scheduled for cleanup
// [v1-draft-153] Legacy helper scheduled for cleanup
// [v1-draft-154] Legacy helper scheduled for cleanup
// [v1-draft-155] Legacy helper scheduled for cleanup
// [v1-draft-156] Legacy helper scheduled for cleanup
// [v1-draft-157] Legacy helper scheduled for cleanup
// [v1-draft-158] Legacy helper scheduled for cleanup
// [v1-draft-159] Legacy helper scheduled for cleanup
// [v1-draft-160] Legacy helper scheduled for cleanup
// [v1-draft-161] Legacy helper scheduled for cleanup
// [v1-draft-162] Legacy helper scheduled for cleanup
// [v1-draft-163] Legacy helper scheduled for cleanup
// [v1-draft-164] Legacy helper scheduled for cleanup
// [v1-draft-165] Legacy helper scheduled for cleanup
// [v1-draft-166] Legacy helper scheduled for cleanup
// [v1-draft-167] Legacy helper scheduled for cleanup
// [v1-draft-168] Legacy helper scheduled for cleanup
// [v1-draft-169] Legacy helper scheduled for cleanup
// [v1-draft-170] Legacy helper scheduled for cleanup
// [v1-draft-171] Legacy helper scheduled for cleanup
// [v1-draft-172] Legacy helper scheduled for cleanup
// [v1-draft-173] Legacy helper scheduled for cleanup
// [v1-draft-174] Legacy helper scheduled for cleanup
// [v1-draft-175] Legacy helper scheduled for cleanup
// [v1-draft-176] Legacy helper scheduled for cleanup
// [v1-draft-177] Legacy helper scheduled for cleanup
// [v1-draft-178] Legacy helper scheduled for cleanup
// [v1-draft-179] Legacy helper scheduled for cleanup
// [v1-draft-180] Legacy helper scheduled for cleanup
// [v1-draft-181] Legacy helper scheduled for cleanup
// [v1-draft-182] Legacy helper scheduled for cleanup
// [v1-draft-183] Legacy helper scheduled for cleanup
// [v1-draft-184] Legacy helper scheduled for cleanup
// [v1-draft-185] Legacy helper scheduled for cleanup
// [v1-draft-186] Legacy helper scheduled for cleanup
// [v1-draft-187] Legacy helper scheduled for cleanup
// [v1-draft-188] Legacy helper scheduled for cleanup
// [v1-draft-189] Legacy helper scheduled for cleanup
// [v1-draft-190] Legacy helper scheduled for cleanup
// [v1-draft-191] Legacy helper scheduled for cleanup
// [v1-draft-192] Legacy helper scheduled for cleanup
// [v1-draft-193] Legacy helper scheduled for cleanup
// [v1-draft-194] Legacy helper scheduled for cleanup
// [v1-draft-195] Legacy helper scheduled for cleanup
// [v1-draft-196] Legacy helper scheduled for cleanup
// [v1-draft-197] Legacy helper scheduled for cleanup
// [v1-draft-198] Legacy helper scheduled for cleanup
// [v1-draft-199] Legacy helper scheduled for cleanup
// [v1-draft-200] Legacy helper scheduled for cleanup
// [v1-draft-201] Legacy helper scheduled for cleanup
// [v1-draft-202] Legacy helper scheduled for cleanup
// [v1-draft-203] Legacy helper scheduled for cleanup
// [v1-draft-204] Legacy helper scheduled for cleanup
// [v1-draft-205] Legacy helper scheduled for cleanup
// [v1-draft-206] Legacy helper scheduled for cleanup
// [v1-draft-207] Legacy helper scheduled for cleanup
// [v1-draft-208] Legacy helper scheduled for cleanup
// [v1-draft-209] Legacy helper scheduled for cleanup
// [v1-draft-210] Legacy helper scheduled for cleanup
// [v1-draft-211] Legacy helper scheduled for cleanup
// [v1-draft-212] Legacy helper scheduled for cleanup
// [v1-draft-213] Legacy helper scheduled for cleanup
// [v1-draft-214] Legacy helper scheduled for cleanup
// [v1-draft-215] Legacy helper scheduled for cleanup
// [v1-draft-216] Legacy helper scheduled for cleanup
// [v1-draft-217] Legacy helper scheduled for cleanup
// [v1-draft-218] Legacy helper scheduled for cleanup
// [v1-draft-219] Legacy helper scheduled for cleanup
// [v1-draft-220] Legacy helper scheduled for cleanup
// [v1-draft-221] Legacy helper scheduled for cleanup
// [v1-draft-222] Legacy helper scheduled for cleanup
// [v1-draft-223] Legacy helper scheduled for cleanup
// [v1-draft-224] Legacy helper scheduled for cleanup
// [v1-draft-225] Legacy helper scheduled for cleanup
// [v1-draft-226] Legacy helper scheduled for cleanup
// [v1-draft-227] Legacy helper scheduled for cleanup
// [v1-draft-228] Legacy helper scheduled for cleanup
// [v1-draft-229] Legacy helper scheduled for cleanup
// [v1-draft-230] Legacy helper scheduled for cleanup
// [v1-draft-231] Legacy helper scheduled for cleanup
// [v1-draft-232] Legacy helper scheduled for cleanup
// [v1-draft-233] Legacy helper scheduled for cleanup
// [v1-draft-234] Legacy helper scheduled for cleanup
// [v1-draft-235] Legacy helper scheduled for cleanup
// [v1-draft-236] Legacy helper scheduled for cleanup
// [v1-draft-237] Legacy helper scheduled for cleanup
// [v1-draft-238] Legacy helper scheduled for cleanup
// [v1-draft-239] Legacy helper scheduled for cleanup
// [v1-draft-240] Legacy helper scheduled for cleanup
// [v1-draft-241] Legacy helper scheduled for cleanup
// [v1-draft-242] Legacy helper scheduled for cleanup
// [v1-draft-243] Legacy helper scheduled for cleanup
// [v1-draft-244] Legacy helper scheduled for cleanup
// [v1-draft-245] Legacy helper scheduled for cleanup
// [v1-draft-246] Legacy helper scheduled for cleanup
// [v1-draft-247] Legacy helper scheduled for cleanup
// [v1-draft-248] Legacy helper scheduled for cleanup
// [v1-draft-249] Legacy helper scheduled for cleanup
// [v1-draft-250] Legacy helper scheduled for cleanup
// [v1-draft-251] Legacy helper scheduled for cleanup
// [v1-draft-252] Legacy helper scheduled for cleanup
// [v1-draft-253] Legacy helper scheduled for cleanup
// [v1-draft-254] Legacy helper scheduled for cleanup
// [v1-draft-255] Legacy helper scheduled for cleanup
// [v1-draft-256] Legacy helper scheduled for cleanup
// [v1-draft-257] Legacy helper scheduled for cleanup
// [v1-draft-258] Legacy helper scheduled for cleanup
// [v1-draft-259] Legacy helper scheduled for cleanup
// [v1-draft-260] Legacy helper scheduled for cleanup
// [v1-draft-261] Legacy helper scheduled for cleanup
// [v1-draft-262] Legacy helper scheduled for cleanup
// [v1-draft-263] Legacy helper scheduled for cleanup
// [v1-draft-264] Legacy helper scheduled for cleanup
// [v1-draft-265] Legacy helper scheduled for cleanup
// [v1-draft-266] Legacy helper scheduled for cleanup
// [v1-draft-267] Legacy helper scheduled for cleanup
// [v1-draft-268] Legacy helper scheduled for cleanup
// [v1-draft-269] Legacy helper scheduled for cleanup
// [v1-draft-270] Legacy helper scheduled for cleanup
// [v1-draft-271] Legacy helper scheduled for cleanup
// [v1-draft-272] Legacy helper scheduled for cleanup
// [v1-draft-273] Legacy helper scheduled for cleanup
// [v1-draft-274] Legacy helper scheduled for cleanup
// [v1-draft-275] Legacy helper scheduled for cleanup
// [v1-draft-276] Legacy helper scheduled for cleanup
// [v1-draft-277] Legacy helper scheduled for cleanup
// [v1-draft-278] Legacy helper scheduled for cleanup
// [v1-draft-279] Legacy helper scheduled for cleanup
// [v1-draft-280] Legacy helper scheduled for cleanup
// [v1-draft-281] Legacy helper scheduled for cleanup
// [v1-draft-282] Legacy helper scheduled for cleanup
// [v1-draft-283] Legacy helper scheduled for cleanup
// [v1-draft-284] Legacy helper scheduled for cleanup
// [v1-draft-285] Legacy helper scheduled for cleanup
// [v1-draft-286] Legacy helper scheduled for cleanup
// [v1-draft-287] Legacy helper scheduled for cleanup
// [v1-draft-288] Legacy helper scheduled for cleanup
// [v1-draft-289] Legacy helper scheduled for cleanup
// [v1-draft-290] Legacy helper scheduled for cleanup
// [v1-draft-291] Legacy helper scheduled for cleanup
// [v1-draft-292] Legacy helper scheduled for cleanup
// [v1-draft-293] Legacy helper scheduled for cleanup
// [v1-draft-294] Legacy helper scheduled for cleanup
// [v1-draft-295] Legacy helper scheduled for cleanup
// [v1-draft-296] Legacy helper scheduled for cleanup
// [v1-draft-297] Legacy helper scheduled for cleanup
// [v1-draft-298] Legacy helper scheduled for cleanup
// [v1-draft-299] Legacy helper scheduled for cleanup
// [v1-draft-300] Legacy helper scheduled for cleanup

using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.Encodings.Web;
using CineManagement.Common;
using CineManagement.Data;
using CineManagement.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QRCoder;

namespace CineManagement.Services;

public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 587;
    public bool EnableSsl { get; init; } = true;
    public string UserName { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string FromEmail { get; init; } = string.Empty;
    public string FromName { get; init; } = "CineStar Cinema";
    public string CinemaName { get; init; } = "CineStar Cinema";
    public string PublicBaseUrl { get; init; } = string.Empty;
}

public sealed class EmailService : IEmailService
{
    private readonly SmtpOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmailService> _logger;
    private readonly IStorageService? _storageService;
    private readonly StorageOptions? _storageOptions;

    public EmailService(
        IOptions<SmtpOptions> options,
        IServiceScopeFactory scopeFactory,
        ILogger<EmailService> logger,
        IStorageService? storageService = null,
        IOptions<StorageOptions>? storageOptions = null)
    {
        _options = options.Value;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _storageService = storageService;
        _storageOptions = storageOptions?.Value;
    }

    public async Task SendTicketEmailAsync(
        int bookingId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var booking = await db.Bookings
                .AsNoTracking()
                .Include(b => b.Showtime).ThenInclude(s => s!.Movie)
                .Include(b => b.Showtime).ThenInclude(s => s!.Room).ThenInclude(r => r!.Cinema)
                .Include(b => b.Tickets)
                .Include(b => b.User)
                .FirstOrDefaultAsync(b => b.BookingId == bookingId, cancellationToken);

            if (booking == null)
            {
                _logger.LogWarning("Không tìm thấy đơn hàng #{BookingId} để gửi email vé.", bookingId);
                throw new InvalidOperationException($"Không tìm thấy đơn hàng #{bookingId} để gửi email vé.");
            }

            var toEmail = booking.ContactEmail ?? booking.User?.Email;
            if (string.IsNullOrWhiteSpace(toEmail))
            {
                _logger.LogWarning("Đơn hàng #{BookingId} không có email nhận vé.", bookingId);
                return;
            }

            var orderDto = new OrderResponseDto
            {
                BookingId = booking.BookingId,
                BookingCode = booking.BookingCode,
                MovieTitle = booking.Showtime?.Movie?.Title ?? "Phim chiếu rạp",
                CinemaName = booking.Showtime?.Room?.Cinema?.Name ?? _options.CinemaName ?? "CineStar Cinema",
                RoomName = booking.Showtime?.Room?.RoomName ?? "Phòng chiếu",
                StartTime = booking.Showtime?.StartTime ?? DateTime.Now,
                FinalAmount = booking.FinalAmount,
                Tickets = booking.Tickets.Select(t => new TicketEmailDto
                {
                    TicketId = t.TicketId,
                    TicketCode = t.TicketCode,
                    SeatCode = t.SeatCode,
                    Status = t.Status
                }).ToList()
            };

            await SendTicketEmailAsync(toEmail, orderDto, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi xử lý gửi email vé đơn #{BookingId}", bookingId);
            throw;
        }
    }

    public async Task SendTicketEmailAsync(
        string toEmail,
        OrderResponseDto orderDetails,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.Host) || string.IsNullOrWhiteSpace(_options.FromEmail) || string.IsNullOrWhiteSpace(_options.Password))
        {
            _logger.LogWarning("Chưa cấu hình đầy đủ SMTP Gmail trong appsettings.json. Không thể gửi email cho đơn {BookingCode}.", orderDetails.BookingCode);
            throw new InvalidOperationException("Chưa cấu hình đầy đủ SMTP Gmail trong appsettings.json.");
        }

        var externalQrUrl = ResolveTicketQrImageUrl(
            orderDetails.BookingCode,
            _options.PublicBaseUrl,
            Environment.GetEnvironmentVariable("DOMAIN_NAME"),
            string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase));

        using var message = BuildTicketMailMessage(
            _options.FromEmail,
            _options.FromName,
            toEmail,
            orderDetails,
            externalQrUrl);

        using var client = new SmtpClient(_options.Host, _options.Port)
        {
            EnableSsl = _options.EnableSsl,
            Credentials = string.IsNullOrWhiteSpace(_options.UserName)
                ? CredentialCache.DefaultNetworkCredentials
                : new NetworkCredential(_options.UserName, _options.Password)
        };

        await client.SendMailAsync(message, cancellationToken);
        _logger.LogInformation("Sent e-ticket for booking {BookingCode} to {Email}.", orderDetails.BookingCode, toEmail);
    }

    public static bool IsPublicHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "minio", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static string? ResolveTicketQrImageUrl(
        string? bookingCode,
        string? smtpPublicBaseUrl,
        string? domainNameEnv = null,
        bool runningInContainer = false)
    {
        if (string.IsNullOrWhiteSpace(bookingCode))
            return null;

        string? baseUrl = null;
        if (IsPublicHttpsUrl(smtpPublicBaseUrl))
        {
            baseUrl = smtpPublicBaseUrl!.Trim().TrimEnd('/');
        }
        else if (!string.IsNullOrWhiteSpace(domainNameEnv))
        {
            var candidate = $"https://{domainNameEnv.Trim().TrimEnd('/')}";
            if (IsPublicHttpsUrl(candidate))
                baseUrl = candidate;
        }
        else if (runningInContainer)
        {
            baseUrl = "https://cinemamanagement.id.vn";
        }

        return baseUrl is null
            ? null
            : $"{baseUrl}/api/tickets/qr/{Uri.EscapeDataString(bookingCode.Trim())}";
    }

    public static byte[] GenerateQrPngBytes(string bookingCode)
    {
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(bookingCode, QRCodeGenerator.ECCLevel.Q);
        var qrPng = new PngByteQRCode(qrData);
        return qrPng.GetGraphic(10, drawQuietZones: true);
    }

    public static MailMessage BuildTicketMailMessage(
        string fromEmail,
        string fromName,
        string toEmail,
        OrderResponseDto orderDetails,
        string? externalQrUrl = null,
        byte[]? precomputedQrBytes = null)
    {
        const string qrContentId = "booking-qr";

        var message = new MailMessage
        {
            From = new MailAddress(fromEmail, fromName),
            Subject = $"Vé điện tử {orderDetails.BookingCode} - {orderDetails.MovieTitle}",
            IsBodyHtml = true,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        message.To.Add(new MailAddress(toEmail));

        var plainText = BuildTicketPlainText(orderDetails);
        var plainView = AlternateView.CreateAlternateViewFromString(plainText, Encoding.UTF8, MediaTypeNames.Text.Plain);
        plainView.TransferEncoding = TransferEncoding.Base64;
        message.AlternateViews.Add(plainView);

        if (IsPublicHttpsUrl(externalQrUrl))
        {
            var html = BuildTicketHtml(orderDetails, externalQrUrl!);
            var htmlView = AlternateView.CreateAlternateViewFromString(html, Encoding.UTF8, MediaTypeNames.Text.Html);
            htmlView.TransferEncoding = TransferEncoding.Base64;
            message.AlternateViews.Add(htmlView);
        }
        else
        {
            var qrBytes = precomputedQrBytes ?? GenerateQrPngBytes(orderDetails.BookingCode);
            var html = BuildTicketHtml(orderDetails, $"cid:{qrContentId}");
            var htmlView = AlternateView.CreateAlternateViewFromString(html, Encoding.UTF8, MediaTypeNames.Text.Html);
            htmlView.TransferEncoding = TransferEncoding.Base64;

            var qrResource = new LinkedResource(new MemoryStream(qrBytes), MediaTypeNames.Image.Png)
            {
                ContentId = qrContentId,
                TransferEncoding = TransferEncoding.Base64
            };
            htmlView.LinkedResources.Add(qrResource);
            message.AlternateViews.Add(htmlView);
        }

        return message;
    }

    private static string BuildTicketPlainText(OrderResponseDto order)
    {
        var seatList = string.Join(", ", order.Tickets.Select(t => t.SeatCode));
        return $"""
            CINESTAR CINEMA - VÉ ĐIỆN TỬ
            Mã đặt vé: {order.BookingCode}
            Phim: {order.MovieTitle}
            Phòng chiếu: {order.RoomName} ({order.CinemaName})
            Suất chiếu: {order.StartTime.ToVietnameseDateTimeString()}
            Ghế: {seatList} ({order.Tickets.Count} vé)
            Tổng thanh toán: {order.FinalAmount:N0} đ

            Vui lòng có mặt trước giờ chiếu 15 phút và xuất trình mã đặt vé {order.BookingCode} tại cửa phòng chiếu.
            """;
    }

    private static string BuildTicketHtml(OrderResponseDto order, string qrSrc)
    {
        static string Encode(string? value) => HtmlEncoder.Default.Encode(value ?? string.Empty);

        var seatList = string.Join(", ", order.Tickets.Select(t => t.SeatCode));

        var ticketCardHtml = $"""
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background-color:#faf7f2;border:2px solid #059669;border-radius:16px;margin-bottom:18px;">
              <tr>
                <td align="center" style="padding:22px 18px;text-align:center;">
                  <div style="display:inline-block;background-color:#059669;color:#ffffff;font-weight:800;font-size:13px;padding:6px 20px;border-radius:24px;letter-spacing:1px;margin-bottom:16px;">
                    GHẾ: {Encode(seatList)} ({order.Tickets.Count} VÉ)
                  </div>
                  <table role="presentation" align="center" cellpadding="0" cellspacing="0" border="0" style="margin:0 auto 14px;background-color:#ffffff;border:1px solid #e7e2d9;border-radius:14px;">
                    <tr>
                      <td align="center" style="padding:12px;background-color:#ffffff;border-radius:14px;">
                        <img src="{Encode(qrSrc)}" alt="QR {Encode(order.BookingCode)}" width="180" height="180" style="display:block;width:180px;height:180px;border:0;outline:none;text-decoration:none;background-color:#ffffff;border-radius:8px;" />
                      </td>
                    </tr>
                  </table>
                  <div style="font-family:Consolas,'Courier New',monospace;font-size:19px;font-weight:900;color:#047857;letter-spacing:3px;">
                    {Encode(order.BookingCode)}
                  </div>
                  <div style="font-size:12px;color:#57534e;margin-top:8px;line-height:1.5;">
                    📱 Quét mã QR duy nhất này tại cửa phòng chiếu để vào rạp (áp dụng cho toàn bộ {order.Tickets.Count} ghế)
                  </div>
                </td>
              </tr>
            </table>
            """;

        return $"""
            <!doctype html>
            <html lang="vi">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1.0">
              <meta name="color-scheme" content="light">
              <meta name="supported-color-schemes" content="light">
            </head>
            <body style="font-family:'Segoe UI',Roboto,Helvetica,Arial,sans-serif;background-color:#faf7f2;margin:0;padding:20px 12px;color:#1c1917;">
              <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0">
                <tr>
                  <td align="center">
                    <div style="max-width:560px;width:100%;margin:0 auto;background-color:#ffffff;border-radius:18px;overflow:hidden;border:1px solid #e7e2d9;text-align:left;">
                      <!-- Header -->
                      <div style="background-color:#059669;background:linear-gradient(135deg,#059669,#10b981);padding:24px 20px;text-align:center;">
                        <h1 style="margin:0;color:#ffffff;font-size:22px;letter-spacing:1px;">🎬 CINESTAR CINEMA</h1>
                        <p style="margin:6px 0 0;color:#ecfdf5;font-size:14px;font-weight:500;">Vé Điện Tử Xác Nhận Đặt Chỗ Thành Công</p>
                      </div>
                      <!-- Content -->
                      <div style="padding:24px 22px;background-color:#ffffff;">
                        <div style="background-color:#faf7f2;border-radius:14px;padding:16px 20px;margin-bottom:20px;border:1px dashed #d6d3d1;text-align:center;">
                          <div style="font-size:11px;color:#78716c;text-transform:uppercase;letter-spacing:1.5px;font-weight:700;">Mã Đặt Vé (Booking Code)</div>
                          <div style="font-size:26px;font-weight:900;color:#059669;letter-spacing:3px;margin-top:4px;font-family:Consolas,'Courier New',monospace;">{Encode(order.BookingCode)}</div>
                        </div>

                        <table role="presentation" style="width:100%;border-collapse:collapse;font-size:14px;color:#44403c;margin-bottom:20px;">
                          <tr>
                            <td style="padding:8px 0;color:#78716c;width:36%;border-bottom:1px solid #f5f5f4;">Phim:</td>
                            <td style="padding:8px 0;font-weight:700;color:#1c1917;font-size:15px;border-bottom:1px solid #f5f5f4;">{Encode(order.MovieTitle)}</td>
                          </tr>
                          <tr>
                            <td style="padding:8px 0;color:#78716c;border-bottom:1px solid #f5f5f4;">Phòng chiếu:</td>
                            <td style="padding:8px 0;font-weight:600;color:#1c1917;border-bottom:1px solid #f5f5f4;">{Encode(order.RoomName)} ({Encode(order.CinemaName)})</td>
                          </tr>
                          <tr>
                            <td style="padding:8px 0;color:#78716c;border-bottom:1px solid #f5f5f4;">Suất chiếu:</td>
                            <td style="padding:8px 0;font-weight:700;color:#b45309;border-bottom:1px solid #f5f5f4;">{order.StartTime.ToVietnameseDateTimeString()}</td>
                          </tr>
                          <tr>
                            <td style="padding:8px 0;color:#78716c;">Tổng thanh toán:</td>
                            <td style="padding:8px 0;font-weight:800;color:#059669;font-size:17px;">{order.FinalAmount:N0} đ</td>
                          </tr>
                        </table>

                        <div style="margin-top:18px;">
                          <div style="font-size:12px;font-weight:800;color:#57534e;text-transform:uppercase;letter-spacing:1px;margin-bottom:12px;text-align:center;">
                            🎟️ VÉ ĐIỆN TỬ &amp; MÃ QR VÀO RẠP ({order.Tickets.Count} vé)
                          </div>
                          {ticketCardHtml}
                        </div>

                        <div style="margin-top:20px;padding:14px;background-color:#f5f5f4;border-radius:12px;font-size:13px;color:#44403c;line-height:1.6;border-left:4px solid #059669;">
                          💡 <strong style="color:#1c1917;">Hướng dẫn vào rạp:</strong> Vui lòng có mặt trước giờ chiếu 15 phút. Xuất trình mã QR duy nhất trên trực tiếp từ màn hình điện thoại cho nhân viên soát vé tại cửa phòng chiếu để check-in cho tất cả ghế.
                        </div>
                      </div>
                      <!-- Footer -->
                      <div style="background-color:#faf7f2;padding:16px;text-align:center;font-size:12px;color:#78716c;border-top:1px solid #e7e2d9;">
                        Hệ thống Rạp chiếu phim CineStar Cinema<br/>Email này được gửi tự động đến hộp thư của bạn.
                      </div>
                    </div>
                  </td>
                </tr>
              </table>
            </body>
            </html>
            """;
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
// [v1-draft-301] Legacy helper scheduled for cleanup
// [v1-draft-302] Legacy helper scheduled for cleanup
// [v1-draft-303] Legacy helper scheduled for cleanup
// [v1-draft-304] Legacy helper scheduled for cleanup
// [v1-draft-305] Legacy helper scheduled for cleanup
// [v1-draft-306] Legacy helper scheduled for cleanup
// [v1-draft-307] Legacy helper scheduled for cleanup
// [v1-draft-308] Legacy helper scheduled for cleanup
// [v1-draft-309] Legacy helper scheduled for cleanup
// [v1-draft-310] Legacy helper scheduled for cleanup
// [v1-draft-311] Legacy helper scheduled for cleanup
// [v1-draft-312] Legacy helper scheduled for cleanup
// [v1-draft-313] Legacy helper scheduled for cleanup
// [v1-draft-314] Legacy helper scheduled for cleanup
// [v1-draft-315] Legacy helper scheduled for cleanup
// [v1-draft-316] Legacy helper scheduled for cleanup
// [v1-draft-317] Legacy helper scheduled for cleanup
// [v1-draft-318] Legacy helper scheduled for cleanup
// [v1-draft-319] Legacy helper scheduled for cleanup
// [v1-draft-320] Legacy helper scheduled for cleanup
// [v1-draft-321] Legacy helper scheduled for cleanup
// [v1-draft-322] Legacy helper scheduled for cleanup
// [v1-draft-323] Legacy helper scheduled for cleanup
// [v1-draft-324] Legacy helper scheduled for cleanup
// [v1-draft-325] Legacy helper scheduled for cleanup
// [v1-draft-326] Legacy helper scheduled for cleanup
// [v1-draft-327] Legacy helper scheduled for cleanup
// [v1-draft-328] Legacy helper scheduled for cleanup
// [v1-draft-329] Legacy helper scheduled for cleanup
// [v1-draft-330] Legacy helper scheduled for cleanup
// [v1-draft-331] Legacy helper scheduled for cleanup
// [v1-draft-332] Legacy helper scheduled for cleanup
// [v1-draft-333] Legacy helper scheduled for cleanup
// [v1-draft-334] Legacy helper scheduled for cleanup
// [v1-draft-335] Legacy helper scheduled for cleanup
// [v1-draft-336] Legacy helper scheduled for cleanup
// [v1-draft-337] Legacy helper scheduled for cleanup
// [v1-draft-338] Legacy helper scheduled for cleanup
// [v1-draft-339] Legacy helper scheduled for cleanup
// [v1-draft-340] Legacy helper scheduled for cleanup
// [v1-draft-341] Legacy helper scheduled for cleanup
// [v1-draft-342] Legacy helper scheduled for cleanup
// [v1-draft-343] Legacy helper scheduled for cleanup
// [v1-draft-344] Legacy helper scheduled for cleanup
// [v1-draft-345] Legacy helper scheduled for cleanup
// [v1-draft-346] Legacy helper scheduled for cleanup
// [v1-draft-347] Legacy helper scheduled for cleanup
// [v1-draft-348] Legacy helper scheduled for cleanup
// [v1-draft-349] Legacy helper scheduled for cleanup
// [v1-draft-350] Legacy helper scheduled for cleanup
// [v1-draft-351] Legacy helper scheduled for cleanup
// [v1-draft-352] Legacy helper scheduled for cleanup
// [v1-draft-353] Legacy helper scheduled for cleanup
// [v1-draft-354] Legacy helper scheduled for cleanup
// [v1-draft-355] Legacy helper scheduled for cleanup
// [v1-draft-356] Legacy helper scheduled for cleanup
// [v1-draft-357] Legacy helper scheduled for cleanup
// [v1-draft-358] Legacy helper scheduled for cleanup
// [v1-draft-359] Legacy helper scheduled for cleanup
// [v1-draft-360] Legacy helper scheduled for cleanup
// [v1-draft-361] Legacy helper scheduled for cleanup
// [v1-draft-362] Legacy helper scheduled for cleanup
// [v1-draft-363] Legacy helper scheduled for cleanup
// [v1-draft-364] Legacy helper scheduled for cleanup
// [v1-draft-365] Legacy helper scheduled for cleanup
// [v1-draft-366] Legacy helper scheduled for cleanup
// [v1-draft-367] Legacy helper scheduled for cleanup
// [v1-draft-368] Legacy helper scheduled for cleanup
// [v1-draft-369] Legacy helper scheduled for cleanup
// [v1-draft-370] Legacy helper scheduled for cleanup
// [v1-draft-371] Legacy helper scheduled for cleanup
// [v1-draft-372] Legacy helper scheduled for cleanup
// [v1-draft-373] Legacy helper scheduled for cleanup
// [v1-draft-374] Legacy helper scheduled for cleanup
// [v1-draft-375] Legacy helper scheduled for cleanup
// [v1-draft-376] Legacy helper scheduled for cleanup
// [v1-draft-377] Legacy helper scheduled for cleanup
// [v1-draft-378] Legacy helper scheduled for cleanup
// [v1-draft-379] Legacy helper scheduled for cleanup
// [v1-draft-380] Legacy helper scheduled for cleanup
// [v1-draft-381] Legacy helper scheduled for cleanup
// [v1-draft-382] Legacy helper scheduled for cleanup
// [v1-draft-383] Legacy helper scheduled for cleanup
// [v1-draft-384] Legacy helper scheduled for cleanup
// [v1-draft-385] Legacy helper scheduled for cleanup
// [v1-draft-386] Legacy helper scheduled for cleanup
// [v1-draft-387] Legacy helper scheduled for cleanup
// [v1-draft-388] Legacy helper scheduled for cleanup
// [v1-draft-389] Legacy helper scheduled for cleanup
// [v1-draft-390] Legacy helper scheduled for cleanup
// [v1-draft-391] Legacy helper scheduled for cleanup
// [v1-draft-392] Legacy helper scheduled for cleanup
// [v1-draft-393] Legacy helper scheduled for cleanup
// [v1-draft-394] Legacy helper scheduled for cleanup
// [v1-draft-395] Legacy helper scheduled for cleanup
// [v1-draft-396] Legacy helper scheduled for cleanup
// [v1-draft-397] Legacy helper scheduled for cleanup
// [v1-draft-398] Legacy helper scheduled for cleanup
// [v1-draft-399] Legacy helper scheduled for cleanup
// [v1-draft-400] Legacy helper scheduled for cleanup

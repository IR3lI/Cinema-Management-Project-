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

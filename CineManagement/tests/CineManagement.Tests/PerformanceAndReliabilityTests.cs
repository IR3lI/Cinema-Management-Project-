using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net.Mime;
using CineManagement.Data;
using CineManagement.DTOs;
using CineManagement.Hubs;
using CineManagement.Modules.Catalog.Domain;
using CineManagement.Modules.Cinemas.Services;
using CineManagement.Modules.Ordering.Domain;
using CineManagement.Modules.Ordering.Services;
using CineManagement.Modules.Payments.Domain;
using CineManagement.Modules.Payments.Services;
using CineManagement.Modules.Ticketing.Domain;
using CineManagement.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CineManagement.Tests;

/// <summary>
/// Kiểm thử tự động cho các yêu cầu Hiệu năng & Độ tin cậy (NFR-PERF-01..05, NFR-REL-01..03).
/// </summary>
public class PerformanceAndReliabilityTests
{
    [Fact]
    public async Task EmailService_WhenSmtpNotConfigured_MustThrowInsteadOfSwallowing()
    {
        var emptyOptions = Options.Create(new SmtpOptions());
        var service = new EmailService(emptyOptions, new DummyScopeFactory(), NullLogger<EmailService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SendTicketEmailAsync("customer@example.com", new OrderResponseDto { BookingCode = "BK2611250001" }));
    }

    [Fact]
    public void EmailService_BuildTicketMailMessage_ShouldEmbedLocalPngQrViaCid()
    {
        var order = new OrderResponseDto
        {
            BookingId = 1,
            BookingCode = "BK2612081540",
            MovieTitle = "Mai",
            CinemaName = "CineStar Cinema",
            RoomName = "Phòng 1 - Standard",
            StartTime = new DateTime(2026, 12, 8, 21, 0, 0),
            FinalAmount = 348000m,
            Tickets =
            [
                new TicketEmailDto { TicketId = 1, TicketCode = "TK1", SeatCode = "E8" },
                new TicketEmailDto { TicketId = 2, TicketCode = "TK2", SeatCode = "E9" }
            ]
        };

        using var message = EmailService.BuildTicketMailMessage(
            "noreply@cinema.com",
            "CineStar Cinema",
            "customer@example.com",
            order);

        var htmlView = Assert.Single(message.AlternateViews, v => v.ContentType.MediaType == MediaTypeNames.Text.Html);
        using var reader = new StreamReader(htmlView.ContentStream);
        var html = reader.ReadToEnd();

        Assert.Contains("cid:booking-qr", html);
        Assert.DoesNotContain("api.qrserver.com", html);

        var qrResource = Assert.Single(htmlView.LinkedResources, r => r.ContentId == "booking-qr");
        Assert.Equal(MediaTypeNames.Image.Png, qrResource.ContentType.MediaType);
        Assert.True(string.IsNullOrEmpty(qrResource.ContentType.Name));

        var header = new byte[4];
        qrResource.ContentStream.Position = 0;
        var read = qrResource.ContentStream.Read(header, 0, header.Length);
        Assert.Equal(4, read);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, header);
    }

    [Fact]
    public void EmailService_BuildTicketMailMessage_WhenExternalHttpsQrUrlProvided_ShouldRenderInlineUrlWithoutAttachments()
    {
        var order = new OrderResponseDto
        {
            BookingId = 2,
            BookingCode = "BK2612084878",
            MovieTitle = "Dune: Part Two",
            CinemaName = "CineStar Quốc Thanh",
            RoomName = "Phòng 3 - IMAX Laser",
            StartTime = new DateTime(2026, 12, 8, 20, 0, 0),
            FinalAmount = 360000m,
            Tickets =
            [
                new TicketEmailDto { TicketId = 1, TicketCode = "TK1", SeatCode = "E7" },
                new TicketEmailDto { TicketId = 2, TicketCode = "TK2", SeatCode = "E8" }
            ]
        };

        const string qrUrl = "https://media.cinemamanagement.id.vn/qrcodes/test.png";
        using var message = EmailService.BuildTicketMailMessage(
            "noreply@cinema.com",
            "CineStar Cinema",
            "customer@example.com",
            order,
            externalQrUrl: qrUrl);

        var plainView = Assert.Single(message.AlternateViews, v => v.ContentType.MediaType == MediaTypeNames.Text.Plain);
        Assert.NotNull(plainView);

        var htmlView = Assert.Single(message.AlternateViews, v => v.ContentType.MediaType == MediaTypeNames.Text.Html);
        using var reader = new StreamReader(htmlView.ContentStream);
        var html = reader.ReadToEnd();

        Assert.Contains(qrUrl, html);
        Assert.DoesNotContain("cid:booking-qr", html);
        Assert.Empty(htmlView.LinkedResources);
        Assert.Empty(message.Attachments);
    }

    [Theory]
    [InlineData("https://media.cinemamanagement.id.vn", true)]
    [InlineData("https://cdn.example.com/qrcodes/a.png", true)]
    [InlineData("http://localhost:9000/cinemanagement-media", false)]
    [InlineData("http://minio:9000/cinemanagement-media", false)]
    [InlineData("https://localhost:5001/media", false)]
    [InlineData("https://127.0.0.1:9000/media", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void EmailService_IsPublicHttpsUrl_ShouldRejectLocalhostAndHttp(string? url, bool expected)
    {
        Assert.Equal(expected, EmailService.IsPublicHttpsUrl(url));
    }

    [Theory]
    [InlineData("BK2612096840", "https://cinemamanagement.id.vn/", null, false, "https://cinemamanagement.id.vn/api/tickets/qr/BK2612096840")]
    [InlineData("BK2612096840", "", "cinemamanagement.id.vn", false, "https://cinemamanagement.id.vn/api/tickets/qr/BK2612096840")]
    [InlineData("BK2612096840", "", null, true, "https://cinemamanagement.id.vn/api/tickets/qr/BK2612096840")]
    [InlineData("BK2612096840", "", null, false, null)]
    public void EmailService_ResolveTicketQrImageUrl_ShouldResolvePublicEndpointOrNullLocally(
        string bookingCode,
        string? smtpPublicBaseUrl,
        string? domainNameEnv,
        bool runningInContainer,
        string? expected)
    {
        var result = EmailService.ResolveTicketQrImageUrl(bookingCode, smtpPublicBaseUrl, domainNameEnv, runningInContainer);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    public void OutboxMessageWorker_ComputeBackoffDelay_ShouldGrowExponentially(int retryCount, int expectedSeconds)
    {
        var delay = OutboxMessageWorker.ComputeBackoffDelay(retryCount);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void SeatHoldConstants_ShouldBeStandardizedToFiveMinutesAndMaxEightSeats()
    {
        Assert.Equal(5, BookingService.DefaultHoldMinutes);
        Assert.Equal(8, BookingService.MaxSeatsPerOrder);

        var dto = new HoldSeatRequestDto();
        Assert.Equal(5, dto.HoldMinutes);

        var seatIdsProp = typeof(HoldSeatRequestDto).GetProperty(nameof(HoldSeatRequestDto.SeatIds));
        var maxLenAttr = seatIdsProp?.GetCustomAttributes(typeof(MaxLengthAttribute), false)
            .Cast<MaxLengthAttribute>()
            .FirstOrDefault();

        Assert.NotNull(maxLenAttr);
        Assert.Equal(8, maxLenAttr!.Length);
    }

    [Fact]
    public void ApplicationDbContext_Model_ShouldDefineAllRequiredCompositeIndexesAndWalkInColumns()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseMySQL("Server=localhost;Port=3306;Database=cinemanagement_test;Uid=root;Pwd=;")
            .Options;

        using var db = new ApplicationDbContext(options);
        var model = db.Model;

        static bool HasIndex(Microsoft.EntityFrameworkCore.Metadata.IEntityType? entity, params string[] colNames)
        {
            Assert.NotNull(entity);
            return entity!.GetIndexes().Any(ix =>
                ix.Properties.Select(p => p.Name).SequenceEqual(colNames));
        }

        var showtimeSeat = model.FindEntityType(typeof(ShowtimeSeat));
        Assert.True(HasIndex(showtimeSeat, nameof(ShowtimeSeat.ShowtimeId), nameof(ShowtimeSeat.SeatId)));
        Assert.True(HasIndex(showtimeSeat, nameof(ShowtimeSeat.Status), nameof(ShowtimeSeat.HoldExpiresAt)));
        Assert.True(HasIndex(showtimeSeat, nameof(ShowtimeSeat.ShowtimeId), nameof(ShowtimeSeat.Status), nameof(ShowtimeSeat.HeldByUserId)));

        var booking = model.FindEntityType(typeof(Booking));
        Assert.True(HasIndex(booking, nameof(Booking.BookingCode)));
        Assert.True(HasIndex(booking, nameof(Booking.UserId), nameof(Booking.ShowtimeId), nameof(Booking.Status)));
        Assert.True(HasIndex(booking, nameof(Booking.UserId), nameof(Booking.BookingTime)));
        Assert.True(HasIndex(booking, nameof(Booking.Status), nameof(Booking.BookingTime)));
        Assert.True(HasIndex(booking, nameof(Booking.BookingCode), nameof(Booking.Status)));

        // T061: Walk-in orders allow UserId = null and track SoldByStaffId
        var userIdProp = booking!.FindProperty(nameof(Booking.UserId));
        var staffIdProp = booking.FindProperty(nameof(Booking.SoldByStaffId));
        Assert.NotNull(userIdProp);
        Assert.True(userIdProp!.IsNullable);
        Assert.NotNull(staffIdProp);
        Assert.True(staffIdProp!.IsNullable);

        var showtime = model.FindEntityType(typeof(Showtime));
        Assert.True(HasIndex(showtime, nameof(Showtime.MovieId), nameof(Showtime.Status), nameof(Showtime.StartTime)));
        Assert.True(HasIndex(showtime, nameof(Showtime.RoomId), nameof(Showtime.StartTime)));

        var outbox = model.FindEntityType(typeof(OutboxMessage));
        Assert.True(HasIndex(outbox, nameof(OutboxMessage.ProcessedAt), nameof(OutboxMessage.RetryCount), nameof(OutboxMessage.NextAttemptAt)));
    }

    [Fact]
    public void SeatBookingHub_ShouldRequireAuthorization()
    {
        var attrs = typeof(SeatBookingHub).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true);
        Assert.NotEmpty(attrs);
    }

    [Fact]
    public async Task SignalR_ParallelSeatBroadcast_ShouldCompleteUnder50ms()
    {
        var stubProxy = new RecordingClientProxy();
        var hubContext = new StubHubContext(stubProxy);

        var items = Enumerable.Range(1, 8)
            .Select(i => new SeatStatusBroadcastItem(i, $"A{i}", "Held", 1, "user-1"))
            .ToList();

        // Warm-up JIT before timing
        await hubContext.BroadcastSeatStatusBatchAsync(1, items.Take(1));
        stubProxy.SentCalls.Clear();

        var sw = Stopwatch.StartNew();
        await hubContext.BroadcastSeatStatusBatchAsync(42, items);
        sw.Stop();

        Assert.Equal(8, stubProxy.SentCalls.Count);
        Assert.True(sw.ElapsedMilliseconds < 50, $"Broadcast mất {sw.ElapsedMilliseconds}ms, vượt ngưỡng 50ms.");
    }

    [Fact]
    public void SeatLayoutService_500SeatRoomValidation_ShouldCompleteUnder20ms()
    {
        var service = new SeatLayoutService();
        var seats = new List<SeatLayoutItem>(500);
        int num = 1;
        for (int r = 1; r <= 25; r++)
        {
            for (int c = 1; c <= 20; c++)
            {
                seats.Add(new SeatLayoutItem
                {
                    GridRow = r,
                    GridCol = c,
                    ColSpan = 1,
                    RowLabel = $"R{r}",
                    SeatNumber = num++
                });
            }
        }

        // Warm-up
        service.ValidateSeatLayout(25, 20, "", "", seats.Take(10));

        var sw = Stopwatch.StartNew();
        var result = service.ValidateSeatLayout(25, 20, "", "", seats);
        sw.Stop();

        Assert.True(result.IsValid);
        Assert.True(sw.ElapsedMilliseconds < 20, $"Validate 500 ghế mất {sw.ElapsedMilliseconds}ms.");
    }

    private sealed class DummyScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new NotImplementedException();
    }

    private sealed class RecordingClientProxy : IClientProxy
    {
        public ConcurrentBag<(string Method, object?[] Args)> SentCalls { get; } = new();

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            SentCalls.Add((method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class StubHubContext(IClientProxy proxy) : IHubContext<SeatBookingHub>
    {
        public IHubClients Clients { get; } = new StubHubClients(proxy);
        public IGroupManager Groups => throw new NotImplementedException();
    }

    private sealed class StubHubClients(IClientProxy proxy) : IHubClients
    {
        public IClientProxy All => proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Client(string connectionId) => proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => proxy;
        public IClientProxy Group(string groupName) => proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => proxy;
        public IClientProxy User(string userId) => proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => proxy;
    }
}

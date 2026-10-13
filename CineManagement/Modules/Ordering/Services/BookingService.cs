using System.Data;
using System.Text.Json;
using CineManagement.Data;
using CineManagement.DTOs;
using CineManagement.Hubs;
using CineManagement.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;

namespace CineManagement.Modules.Ordering.Services;

public class BookingService : IBookingService
{
    public const int DefaultHoldMinutes = 5;
    public const int MaxSeatsPerOrder = 8;

    private readonly ApplicationDbContext _db;
    private readonly IHubContext<SeatBookingHub> _hubContext;
    private readonly ILogger<BookingService> _logger;
    private readonly IMemoryCache? _cache;

    public BookingService(
        ApplicationDbContext db,
        IHubContext<SeatBookingHub> hubContext,
        ILogger<BookingService> logger,
        IMemoryCache? cache = null)
    {
        _db = db;
        _hubContext = hubContext;
        _logger = logger;
        _cache = cache;
    }

    public async Task<SeatMapDto> GetSeatMapAsync(
        int showtimeId,
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var showtime = await _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Movie)
            .Include(s => s.Room)
            .FirstOrDefaultAsync(s => s.ShowtimeId == showtimeId, cancellationToken);

        if (showtime?.Room == null || showtime.Movie == null)
            throw new InvalidOperationException("Suất chiếu không tồn tại.");

        var now = DateTime.UtcNow;

        // Query all ShowtimeSeats for this showtime with Seat and SeatType
        var showtimeSeats = await _db.ShowtimeSeats
            .AsNoTracking()
            .Include(ss => ss.Seat)
                .ThenInclude(s => s!.SeatType)
            .Where(ss => ss.ShowtimeId == showtimeId && ss.Seat != null && ss.Seat.IsActive)
            .ToListAsync(cancellationToken);

        // Active SeatTypes for UI legend (cached 5 minutes)
        List<SeatType> seatTypes;
        if (_cache != null)
        {
            seatTypes = await _cache.GetOrCreateAsync("active_seat_types", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await _db.SeatTypes
                    .AsNoTracking()
                    .Where(st => st.IsActive)
                    .OrderBy(st => st.SeatTypeId)
                    .ToListAsync(cancellationToken);
            }) ?? new List<SeatType>();
        }
        else
        {
            seatTypes = await _db.SeatTypes
                .AsNoTracking()
                .Where(st => st.IsActive)
                .OrderBy(st => st.SeatTypeId)
                .ToListAsync(cancellationToken);
        }

        var legend = seatTypes.Select(st => new SeatTypeLegendDto
        {
            SeatTypeId = st.SeatTypeId,
            Code = st.Code,
            Name = st.Name,
            Surcharge = st.Surcharge,
            ColSpan = st.ColSpan,
            ColorCode = st.ColorCode,
            Description = st.Description
        }).ToList();

        DateTime? myHoldExpires = null;
        if (!string.IsNullOrEmpty(userId))
        {
            var myHolds = showtimeSeats
                .Where(ss => ss.HeldByUserId == userId
                          && ss.Status == ShowtimeSeatStatus.Held
                          && ss.HoldExpiresAt > now)
                .ToList();

            if (myHolds.Count > 0)
                myHoldExpires = myHolds.Max(ss => ss.HoldExpiresAt);
        }

        var allCells = showtimeSeats.Select(ss =>
        {
            var seat = ss.Seat!;
            var st = seat.SeatType;

            // Tự động coi các ghế đang Held nhưng HoldExpiresAt <= UtcNow là Available
            var effectiveStatus = ss.Status;
            if (effectiveStatus == ShowtimeSeatStatus.Held && ss.HoldExpiresAt <= now)
            {
                effectiveStatus = ShowtimeSeatStatus.Available;
            }

            var availabilityStatus = effectiveStatus switch
            {
                ShowtimeSeatStatus.Reserved => SeatAvailabilityStatus.Sold,
                ShowtimeSeatStatus.Held => SeatAvailabilityStatus.Held,
                _ => SeatAvailabilityStatus.Available
            };

            var isHeldByMe = availabilityStatus == SeatAvailabilityStatus.Held
                          && !string.IsNullOrEmpty(userId)
                          && ss.HeldByUserId == userId;

            var surcharge = st?.Surcharge ?? 0m;
            var price = showtime.TicketPrice + surcharge;

            return new SeatCellDto
            {
                ShowtimeSeatId = ss.ShowtimeSeatId,
                SeatId = ss.SeatId,
                SeatCode = $"{seat.RowLabel}{seat.SeatNumber}",
                RowLabel = seat.RowLabel,
                SeatNumber = seat.SeatNumber,
                GridRow = seat.GridRow,
                GridCol = seat.GridCol,
                ColSpan = st?.ColSpan ?? 1,
                ColorCode = st?.ColorCode ?? "#6c757d",
                SeatTypeId = seat.SeatTypeId,
                SeatTypeCode = st?.Code ?? "STANDARD",
                SeatTypeName = st?.Name ?? "Thường",
                SeatType = seat.SeatTypeLegacy,
                Status = availabilityStatus,
                IsHeldByCurrentUser = isHeldByMe,
                Price = price
            };
        })
        .OrderBy(c => c.GridRow)
        .ThenBy(c => c.GridCol)
        .ToList();

        var rows = allCells
            .GroupBy(c => c.RowLabel)
            .OrderBy(g => g.First().GridRow)
            .Select(g => new SeatRowDto
            {
                RowLabel = g.Key,
                GridRow = g.First().GridRow,
                Seats = g.ToList()
            })
            .ToList();

        var totalSeats = allCells.Count;
        var availableSeats = allCells.Count(c => c.Status == SeatAvailabilityStatus.Available);

        return new SeatMapDto
        {
            ShowtimeId = showtime.ShowtimeId,
            MovieId = showtime.MovieId,
            MovieTitle = showtime.Movie.Title,
            RoomId = showtime.RoomId,
            RoomName = showtime.Room.RoomName,
            TotalRows = showtime.Room.TotalRows,
            TotalCols = showtime.Room.TotalCols,
            StartTime = showtime.StartTime,
            BaseTicketPrice = showtime.TicketPrice,
            TotalSeats = totalSeats,
            AvailableSeats = availableSeats,
            MyHoldExpiresAt = myHoldExpires,
            SeatTypes = legend,
            Rows = rows,
            AllSeats = allCells
        };
    }

    public async Task<HoldSeatResponseDto> HoldSeatAsync(
        string userId,
        HoldSeatRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var seatIds = request.SeatIds.Distinct().ToList();
        if (seatIds.Count == 0)
        {
            return new HoldSeatResponseDto
            {
                Success = false,
                Message = "Vui lòng chọn ít nhất một ghế."
            };
        }

        if (seatIds.Count > MaxSeatsPerOrder)
        {
            return new HoldSeatResponseDto
            {
                Success = false,
                Message = $"Bạn chỉ có thể chọn tối đa {MaxSeatsPerOrder} ghế trong một đơn hàng."
            };
        }

        var holdMinutes = request.HoldMinutes > 0 ? request.HoldMinutes : DefaultHoldMinutes;
        var now = DateTime.UtcNow;
        var expiresAt = now.AddMinutes(holdMinutes);

        using var transaction = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            var showtime = await _db.Showtimes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.ShowtimeId == request.ShowtimeId, cancellationToken);

            if (showtime == null || showtime.Status != ShowtimeStatus.Available)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = "Suất chiếu không khả dụng."
                };
            }

            // Truy vấn trực tiếp ShowtimeSeats cần giữ (có ConcurrencyCheck Version)
            var targetSeats = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            if (targetSeats.Count != seatIds.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = "Một số ghế không tồn tại trong suất chiếu này."
                };
            }

            var conflictSeats = new List<string>();
            var conflictSeatIds = new List<int>();

            foreach (var ss in targetSeats)
            {
                // Nếu đã bán
                if (ss.Status == ShowtimeSeatStatus.Reserved)
                {
                    var code = ss.Seat != null ? $"{ss.Seat.RowLabel}{ss.Seat.SeatNumber}" : $"#{ss.SeatId}";
                    conflictSeats.Add(code);
                    conflictSeatIds.Add(ss.SeatId);
                }
                // Nếu đang bị người khác giữ còn hạn
                else if (ss.Status == ShowtimeSeatStatus.Held && ss.HeldByUserId != userId && ss.HoldExpiresAt > now)
                {
                    var code = ss.Seat != null ? $"{ss.Seat.RowLabel}{ss.Seat.SeatNumber}" : $"#{ss.SeatId}";
                    conflictSeats.Add(code);
                    conflictSeatIds.Add(ss.SeatId);
                }
            }

            if (conflictSeats.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = $"Ghế {string.Join(", ", conflictSeats)} đang được người khác giữ hoặc đã đặt.",
                    ConflictSeatIds = conflictSeatIds
                };
            }

            // Giải phóng các ghế trước đó user đang giữ ở suất này mà không nằm trong request mới
            var previousHolds = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId
                          && ss.HeldByUserId == userId
                          && ss.Status == ShowtimeSeatStatus.Held
                          && !seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            foreach (var prev in previousHolds)
            {
                prev.Status = ShowtimeSeatStatus.Available;
                prev.HeldByUserId = null;
                prev.HoldExpiresAt = null;
                prev.Version++;
                prev.UpdatedAt = now;
            }

            // Cập nhật trạng thái giữ ghế mới
            foreach (var ss in targetSeats)
            {
                ss.Status = ShowtimeSeatStatus.Held;
                ss.HeldByUserId = userId;
                ss.HoldExpiresAt = expiresAt;
                ss.Version++;
                ss.UpdatedAt = now;
            }

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            // Broadcast SignalR thời gian thực cho các client đang mở cùng suất chiếu
            try
            {
                var updates = previousHolds
                    .Select(prev => new SeatStatusBroadcastItem(
                        prev.SeatId,
                        prev.Seat?.SeatCode ?? $"#{prev.SeatId}",
                        "Available",
                        0,
                        null))
                    .Concat(targetSeats.Select(ss => new SeatStatusBroadcastItem(
                        ss.SeatId,
                        ss.Seat?.SeatCode ?? $"#{ss.SeatId}",
                        "Held",
                        1,
                        userId)));

                await _hubContext.BroadcastSeatStatusBatchAsync(request.ShowtimeId, updates, cancellationToken);
            }
            catch (Exception hubEx)
            {
                _logger.LogWarning(hubEx, "Không thể phát SignalR khi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            }

            return new HoldSeatResponseDto
            {
                Success = true,
                Message = $"Đã giữ {seatIds.Count} ghế trong {holdMinutes} phút.",
                ExpiresAt = expiresAt,
                HeldSeatIds = seatIds
            };
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(ex, "DbUpdateConcurrencyException khi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            return new HoldSeatResponseDto
            {
                Success = false,
                Message = "Ghế vừa được người khác giữ. Vui lòng chọn ghế khác.",
                ConflictSeatIds = seatIds
            };
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogError(ex, "Lỗi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            throw;
        }
    }

    public async Task<bool> ReleaseSeatAsync(
        string userId,
        int showtimeId,
        List<int>? seatIds = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.ShowtimeSeats
            .Include(ss => ss.Seat)
            .Where(ss => ss.ShowtimeId == showtimeId
                      && ss.HeldByUserId == userId
                      && ss.Status == ShowtimeSeatStatus.Held);

        if (seatIds != null && seatIds.Count > 0)
        {
            query = query.Where(ss => seatIds.Contains(ss.SeatId));
        }

        var seats = await query.ToListAsync(cancellationToken);
        if (seats.Count == 0) return true;

        var now = DateTime.UtcNow;
        foreach (var ss in seats)
        {
            ss.Status = ShowtimeSeatStatus.Available;
            ss.HeldByUserId = null;
            ss.HoldExpiresAt = null;
            ss.Version++;
            ss.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            var updates = seats.Select(ss => new SeatStatusBroadcastItem(
                ss.SeatId,
                ss.Seat?.SeatCode ?? $"#{ss.SeatId}",
                "Available",
                0,
                null));

            await _hubContext.BroadcastSeatStatusBatchAsync(showtimeId, updates, cancellationToken);
        }
        catch (Exception hubEx)
        {
            _logger.LogWarning(hubEx, "Không thể phát SignalR khi nhả ghế suất {ShowtimeId}", showtimeId);
        }

        return true;
    }

    public async Task<BookingResponseDto> CalculateTotalAmountAsync(
        BookingRequestDto request,
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        var quote = await BuildQuoteAsync(request, userId, persistVoucherCheck: false, cancellationToken);
        return MapQuoteToResponse(quote, booking: null, holdExpiresAt: null);
    }

    public async Task<BookingResponseDto> CreateBookingAsync(
        string userId,
        BookingRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var seatIds = request.SeatIds.Distinct().ToList();
        if (seatIds.Count == 0)
            throw new InvalidOperationException("Vui lòng chọn ít nhất một ghế.");

        using var transaction = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            var now = DateTime.UtcNow;

            // Kiểm tra các ghế phải đang được user giữ hợp lệ trên ShowtimeSeats
            var showtimeSeats = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                    .ThenInclude(s => s!.SeatType)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            if (showtimeSeats.Count != seatIds.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new InvalidOperationException("Một hoặc nhiều ghế không hợp lệ.");
            }

            var invalidSeats = showtimeSeats
                .Where(ss => ss.Status != ShowtimeSeatStatus.Held
                          || ss.HeldByUserId != userId
                          || ss.HoldExpiresAt <= now)
                .ToList();

            if (invalidSeats.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new InvalidOperationException("Ghế chưa được giữ hoặc thời gian giữ chỗ đã hết. Vui lòng chọn lại ghế.");
            }

            var quote = await BuildQuoteAsync(request, userId, persistVoucherCheck: true, cancellationToken);

            var booking = new Booking
            {
                UserId = userId,
                ShowtimeId = request.ShowtimeId,
                VoucherId = quote.Voucher?.VoucherId,
                BookingCode = await GenerateUniqueBookingCodeAsync(cancellationToken),
                BookingTime = now,
                TicketAmount = quote.TicketAmount,
                FnBAmount = quote.FnBAmount,
                TotalAmount = quote.TotalAmount,
                DiscountAmount = quote.DiscountAmount,
                FinalAmount = quote.FinalAmount,
                Status = BookingStatus.Pending,
                PaymentStatus = PaymentStatus.Unpaid,
                PaymentMethod = request.PaymentMethod,
                PaymentReference = $"PAY-{Guid.NewGuid():N}"[..20],
                PaidAt = null,
                ContactEmail = request.ContactEmail,
                ContactPhone = request.ContactPhone,
                CreatedAt = now
            };

            _db.Bookings.Add(booking);
            await _db.SaveChangesAsync(cancellationToken);

            // 1. Tạo Tickets với ShowtimeSeatId (Status = Held khi chưa thanh toán)
            var seatLookup = showtimeSeats.ToDictionary(ss => ss.SeatId);
            foreach (var line in quote.TicketLines)
            {
                var ss = seatLookup[line.SeatId];
                var ticketCode = GenerateTicketCode();
                _db.Tickets.Add(new Ticket
                {
                    BookingId = booking.BookingId,
                    ShowtimeId = request.ShowtimeId,
                    SeatId = line.SeatId,
                    ShowtimeSeatId = ss.ShowtimeSeatId,
                    TicketCode = ticketCode,
                    SeatCode = line.SeatCode,
                    UnitPrice = line.UnitPrice,
                    Status = TicketStatus.Held,
                    QrPayload = ticketCode,
                    CreatedAt = now
                });
            }

            // 2. Tạo BookingConcessions
            foreach (var line in quote.FnBLines)
            {
                _db.BookingConcessions.Add(new BookingConcession
                {
                    BookingId = booking.BookingId,
                    FoodItemId = line.FoodItemId,
                    Quantity = line.Quantity,
                    UnitPrice = line.UnitPrice,
                    ItemName = line.ItemName,
                    CreatedAt = now
                });
            }

            // 3. Gia hạn trạng thái Held trên ShowtimeSeats trong 5 phút chờ thanh toán (tăng Version)
            var holdExpiresAt = now.AddMinutes(DefaultHoldMinutes);
            foreach (var ss in showtimeSeats)
            {
                ss.Status = ShowtimeSeatStatus.Held;
                ss.HeldByUserId = userId;
                ss.HoldExpiresAt = holdExpiresAt;
                ss.Version++;
                ss.UpdatedAt = now;
            }

            // 4. Tạo bản ghi Payment chuẩn ở trạng thái Unpaid (chờ thanh toán VietQR)
            _db.Payments.Add(new Payment
            {
                BookingId = booking.BookingId,
                Amount = booking.FinalAmount,
                Method = request.PaymentMethod,
                Provider = PaymentProvider.VietQR,
                TransactionCode = booking.PaymentReference,
                Status = PaymentStatus.Unpaid,
                PaidAt = null,
                CreatedAt = now
            });

            // 5. Cập nhật lượt dùng Voucher nếu có
            if (quote.Voucher != null)
            {
                var voucher = await _db.Vouchers
                    .FirstAsync(v => v.VoucherId == quote.Voucher.VoucherId, cancellationToken);

                if (voucher.UsageLimit.HasValue && voucher.UsedCount >= voucher.UsageLimit.Value)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw new InvalidOperationException("Mã giảm giá vừa hết lượt sử dụng.");
                }

                voucher.UsedCount++;
                voucher.UpdatedAt = now;
            }

            // 6. Transactional Outbox Pattern: Ghi thông điệp gửi vé email trong cùng Transaction nguyên tử
            if (!string.IsNullOrWhiteSpace(request.ContactEmail))
            {
                var outboxPayload = JsonSerializer.Serialize(new
                {
                    BookingId = booking.BookingId,
                    BookingCode = booking.BookingCode,
                    RecipientEmail = request.ContactEmail.Trim()
                });

                _db.OutboxMessages.Add(new OutboxMessage
                {
                    Type = "TicketEmail",
                    Payload = outboxPayload,
                    CreatedAt = now,
                    RetryCount = 0,
                    MaxRetries = 3
                });
            }

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            booking.Tickets = await _db.Tickets
                .Where(t => t.BookingId == booking.BookingId)
                .ToListAsync(cancellationToken);
            booking.BookingConcessions = await _db.BookingConcessions
                .Where(o => o.BookingId == booking.BookingId)
                .ToListAsync(cancellationToken);
            booking.Voucher = quote.Voucher;

            return MapQuoteToResponse(quote, booking, holdExpiresAt: holdExpiresAt);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(ex, "DbUpdateConcurrencyException khi tạo booking suất {ShowtimeId}", request.ShowtimeId);
            throw new InvalidOperationException("Ghế vừa được người khác đặt hoặc đã thay đổi trạng thái. Vui lòng chọn lại.");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<Quote> BuildQuoteAsync(
        BookingRequestDto request,
        string? userId,
        bool persistVoucherCheck,
        CancellationToken cancellationToken)
    {
        var seatIds = request.SeatIds.Distinct().ToList();

        var showtime = await _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Room)
            .FirstOrDefaultAsync(s => s.ShowtimeId == request.ShowtimeId, cancellationToken);

        if (showtime?.Room == null)
            throw new InvalidOperationException("Suất chiếu không tồn tại.");

        var showtimeSeats = await _db.ShowtimeSeats
            .AsNoTracking()
            .Include(ss => ss.Seat)
                .ThenInclude(s => s!.SeatType)
            .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
            .ToListAsync(cancellationToken);

        if (showtimeSeats.Count != seatIds.Count)
            throw new InvalidOperationException("Một hoặc nhiều ghế không hợp lệ.");

        var ticketLines = showtimeSeats
            .OrderBy(ss => ss.Seat!.RowLabel)
            .ThenBy(ss => ss.Seat!.SeatNumber)
            .Select(ss =>
            {
                var seat = ss.Seat!;
                var surcharge = seat.SeatType?.Surcharge ?? 0m;
                var unitPrice = showtime.TicketPrice + surcharge;

                return new BookingTicketLineDto
                {
                    SeatId = ss.SeatId,
                    SeatCode = $"{seat.RowLabel}{seat.SeatNumber}",
                    UnitPrice = unitPrice,
                    Status = TicketStatus.Held
                };
            })
            .ToList();

        var ticketAmount = ticketLines.Sum(t => t.UnitPrice);

        var fnbLines = new List<BookingFnBLineDto>();
        foreach (var item in request.FnBItems.Where(x => x.Quantity > 0))
        {
            var food = await _db.FoodItems
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.FoodItemId == item.FoodItemId && f.IsAvailable, cancellationToken);

            if (food == null)
                throw new InvalidOperationException($"Món F&B #{item.FoodItemId} không còn phục vụ.");

            fnbLines.Add(new BookingFnBLineDto
            {
                FoodItemId = food.FoodItemId,
                ItemName = food.Name,
                Quantity = item.Quantity,
                UnitPrice = food.Price,
                SubTotal = food.Price * item.Quantity
            });
        }

        var fnbAmount = fnbLines.Sum(x => x.SubTotal);
        var total = ticketAmount + fnbAmount;

        var voucherResult = await TryApplyVoucherAsync(
            request.VoucherCode,
            total,
            userId,
            persistVoucherCheck,
            cancellationToken);

        var discount = voucherResult.Discount;
        var finalAmount = Math.Max(0, total - discount);

        return new Quote
        {
            ShowtimeId = request.ShowtimeId,
            PaymentMethod = request.PaymentMethod,
            TicketAmount = ticketAmount,
            FnBAmount = fnbAmount,
            TotalAmount = total,
            DiscountAmount = discount,
            FinalAmount = finalAmount,
            Voucher = voucherResult.Voucher,
            VoucherCode = voucherResult.Code,
            VoucherMessage = voucherResult.Message,
            VoucherApplied = voucherResult.Applied,
            TicketLines = ticketLines,
            FnBLines = fnbLines
        };
    }

    private async Task<(Voucher? Voucher, string? Code, string? Message, bool Applied, decimal Discount)> TryApplyVoucherAsync(
        string? code,
        decimal subtotal,
        string? userId,
        bool strictUsage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
            return (null, null, null, false, 0);

        var normalized = code.Trim().ToUpperInvariant();
        var now = DateTime.UtcNow;

        var voucher = await _db.Vouchers
            .FirstOrDefaultAsync(v => v.Code == normalized, cancellationToken);

        if (voucher == null || !voucher.IsActive)
            return (null, normalized, "Mã giảm giá không hợp lệ hoặc đã hết hạn.", false, 0);

        if (voucher.ValidFrom > now || voucher.ValidTo.Date < now.Date)
            return (null, normalized, "Mã giảm giá không hợp lệ hoặc đã hết hạn.", false, 0);

        if (voucher.UsageLimit.HasValue && voucher.UsedCount >= voucher.UsageLimit.Value)
            return (null, normalized, "Mã giảm giá đã được sử dụng hết.", false, 0);

        if (voucher.MinOrderAmount > 0 && subtotal < voucher.MinOrderAmount)
        {
            return (null, normalized,
                $"Đơn tối thiểu {voucher.MinOrderAmount:N0} VNĐ để dùng mã này.",
                false, 0);
        }

        if (!string.IsNullOrEmpty(userId) && voucher.PerUserLimit > 0)
        {
            var usedByUser = await _db.Bookings.CountAsync(
                b => b.UserId == userId
                  && b.VoucherId == voucher.VoucherId
                  && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Pending),
                cancellationToken);

            if (usedByUser >= voucher.PerUserLimit)
                return (null, normalized, "Bạn đã dùng hết lượt cho mã này.", false, 0);
        }

        decimal discount;
        if (voucher.DiscountType == DiscountType.FixedAmount)
            discount = voucher.DiscountAmount;
        else
            discount = Math.Round(subtotal * voucher.DiscountPercent / 100, 0, MidpointRounding.AwayFromZero);

        if (voucher.MaxDiscountAmount.HasValue)
            discount = Math.Min(discount, voucher.MaxDiscountAmount.Value);

        discount = Math.Min(discount, subtotal);

        _ = strictUsage;
        return (voucher, voucher.Code, $"Áp dụng thành công! Giảm {discount:N0} VNĐ", true, discount);
    }

    private static BookingResponseDto MapQuoteToResponse(Quote quote, Booking? booking, DateTime? holdExpiresAt)
    {
        var tickets = booking?.Tickets.Count > 0
            ? booking.Tickets.Select(t => new BookingTicketLineDto
            {
                TicketId = t.TicketId,
                TicketCode = t.TicketCode,
                SeatId = t.SeatId,
                SeatCode = t.SeatCode,
                UnitPrice = t.UnitPrice,
                Status = t.Status
            }).ToList()
            : quote.TicketLines;

        var fnb = booking?.BookingConcessions.Count > 0
            ? booking.BookingConcessions.Select(o => new BookingFnBLineDto
            {
                FoodItemId = o.FoodItemId,
                ItemName = o.ItemName ?? string.Empty,
                Quantity = o.Quantity,
                UnitPrice = o.UnitPrice,
                SubTotal = o.UnitPrice * o.Quantity
            }).ToList()
            : quote.FnBLines;

        return new BookingResponseDto
        {
            BookingId = booking?.BookingId ?? 0,
            BookingCode = booking?.BookingCode ?? string.Empty,
            ShowtimeId = quote.ShowtimeId,
            Status = booking?.Status ?? BookingStatus.Pending,
            PaymentStatus = booking?.PaymentStatus ?? PaymentStatus.Unpaid,
            PaymentMethod = booking?.PaymentMethod ?? quote.PaymentMethod,
            TicketAmount = quote.TicketAmount,
            FnBAmount = quote.FnBAmount,
            TotalAmount = quote.TotalAmount,
            DiscountAmount = quote.DiscountAmount,
            FinalAmount = quote.FinalAmount,
            VoucherCode = quote.VoucherCode,
            VoucherMessage = quote.VoucherMessage,
            VoucherApplied = quote.VoucherApplied,
            HoldExpiresAt = holdExpiresAt,
            PaidAt = booking?.PaidAt,
            Tickets = tickets,
            FnBItems = fnb
        };
    }

    private async Task<string> GenerateUniqueBookingCodeAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 8; i++)
        {
            var code = "BK" + DateTime.UtcNow.ToString("yyMMdd") + Random.Shared.Next(1000, 9999);
            var exists = await _db.Bookings.AnyAsync(b => b.BookingCode == code, cancellationToken);
            if (!exists)
                return code;
        }

        return "BK" + DateTime.UtcNow.ToString("yyMMddHHmmss") + Random.Shared.Next(10, 99);
    }

    private static string GenerateTicketCode()
        => "TCK" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private sealed class Quote
    {
        public int ShowtimeId { get; init; }
        public PaymentMethod PaymentMethod { get; init; }
        public decimal TicketAmount { get; init; }
        public decimal FnBAmount { get; init; }
        public decimal TotalAmount { get; init; }
        public decimal DiscountAmount { get; init; }
        public decimal FinalAmount { get; init; }
        public Voucher? Voucher { get; init; }
        public string? VoucherCode { get; init; }
        public string? VoucherMessage { get; init; }
        public bool VoucherApplied { get; init; }
        public List<BookingTicketLineDto> TicketLines { get; init; } = [];
        public List<BookingFnBLineDto> FnBLines { get; init; } = [];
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
// [v1-draft-401] Legacy helper scheduled for cleanup
// [v1-draft-402] Legacy helper scheduled for cleanup
// [v1-draft-403] Legacy helper scheduled for cleanup
// [v1-draft-404] Legacy helper scheduled for cleanup
// [v1-draft-405] Legacy helper scheduled for cleanup
// [v1-draft-406] Legacy helper scheduled for cleanup
// [v1-draft-407] Legacy helper scheduled for cleanup
// [v1-draft-408] Legacy helper scheduled for cleanup
// [v1-draft-409] Legacy helper scheduled for cleanup
// [v1-draft-410] Legacy helper scheduled for cleanup
// [v1-draft-411] Legacy helper scheduled for cleanup
// [v1-draft-412] Legacy helper scheduled for cleanup
// [v1-draft-413] Legacy helper scheduled for cleanup
// [v1-draft-414] Legacy helper scheduled for cleanup
// [v1-draft-415] Legacy helper scheduled for cleanup
// [v1-draft-416] Legacy helper scheduled for cleanup
// [v1-draft-417] Legacy helper scheduled for cleanup
// [v1-draft-418] Legacy helper scheduled for cleanup
// [v1-draft-419] Legacy helper scheduled for cleanup
// [v1-draft-420] Legacy helper scheduled for cleanup
// [v1-draft-421] Legacy helper scheduled for cleanup
// [v1-draft-422] Legacy helper scheduled for cleanup
// [v1-draft-423] Legacy helper scheduled for cleanup
// [v1-draft-424] Legacy helper scheduled for cleanup
// [v1-draft-425] Legacy helper scheduled for cleanup
// [v1-draft-426] Legacy helper scheduled for cleanup
// [v1-draft-427] Legacy helper scheduled for cleanup
// [v1-draft-428] Legacy helper scheduled for cleanup
// [v1-draft-429] Legacy helper scheduled for cleanup
// [v1-draft-430] Legacy helper scheduled for cleanup
// [v1-draft-431] Legacy helper scheduled for cleanup
// [v1-draft-432] Legacy helper scheduled for cleanup
// [v1-draft-433] Legacy helper scheduled for cleanup
// [v1-draft-434] Legacy helper scheduled for cleanup
// [v1-draft-435] Legacy helper scheduled for cleanup
// [v1-draft-436] Legacy helper scheduled for cleanup
// [v1-draft-437] Legacy helper scheduled for cleanup
// [v1-draft-438] Legacy helper scheduled for cleanup
// [v1-draft-439] Legacy helper scheduled for cleanup
// [v1-draft-440] Legacy helper scheduled for cleanup
// [v1-draft-441] Legacy helper scheduled for cleanup
// [v1-draft-442] Legacy helper scheduled for cleanup
// [v1-draft-443] Legacy helper scheduled for cleanup
// [v1-draft-444] Legacy helper scheduled for cleanup
// [v1-draft-445] Legacy helper scheduled for cleanup
// [v1-draft-446] Legacy helper scheduled for cleanup
// [v1-draft-447] Legacy helper scheduled for cleanup
// [v1-draft-448] Legacy helper scheduled for cleanup
// [v1-draft-449] Legacy helper scheduled for cleanup
// [v1-draft-450] Legacy helper scheduled for cleanup

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using CineManagement.Data;
using CineManagement.Models;
using CineManagement.ViewModels;

namespace CineManagement.Controllers;

[Authorize(Roles = "Admin")]
public class ScreeningRoomController : Controller
{
    private readonly ApplicationDbContext _context;

    public ScreeningRoomController(ApplicationDbContext context)
    {
        _context = context;
    }

    // ── Index ─────────────────────────────────────────────────────────────
    public async Task<IActionResult> Index()
    {
        var rooms = await _context.ScreeningRooms
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Cinema)
            .Include(r => r.Seats)
            .Include(r => r.Showtimes)
            .OrderBy(r => r.RoomName)
            .ToListAsync();
        return View(rooms);
    }

    // ── Details (2D Matrix Grid Seat Map) ──────────────────────────────────
    public async Task<IActionResult> Details(int id)
    {
        var room = await _context.ScreeningRooms
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Cinema)
            .Include(r => r.Seats.OrderBy(s => s.GridRow).ThenBy(s => s.GridCol))
                .ThenInclude(s => s.SeatType)
            .FirstOrDefaultAsync(r => r.RoomId == id);

        if (room == null) return NotFound();

        ViewBag.SeatTypes = await _context.SeatTypes.AsNoTracking().OrderBy(st => st.SeatTypeId).ToListAsync();
        ViewBag.FutureShowtimesCount = await _context.Showtimes
            .CountAsync(s => s.RoomId == id && s.StartTime >= DateTime.UtcNow);

        return View(room);
    }

    // ── Visual Seat Layout Builder Studio ──────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> LayoutBuilder(int id)
    {
        var room = await _context.ScreeningRooms
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Cinema)
            .Include(r => r.Seats.OrderBy(s => s.GridRow).ThenBy(s => s.GridCol))
                .ThenInclude(s => s.SeatType)
            .FirstOrDefaultAsync(r => r.RoomId == id);

        if (room == null) return NotFound();

        ViewBag.SeatTypes = await _context.SeatTypes.AsNoTracking().OrderBy(st => st.SeatTypeId).ToListAsync();
        ViewBag.FutureShowtimesCount = await _context.Showtimes
            .CountAsync(s => s.RoomId == id && s.StartTime >= DateTime.UtcNow);

        return View(room);
    }

    // Sơ đồ phòng chiếu sử dụng DTOs từ CineManagement.Modules.Cinemas.DTOs

    // ── API Lưu Sơ đồ Phòng Chiếu Trực quan ──────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveSeatLayout([FromBody] SaveSeatLayoutRequest request)
    {
        if (request == null || request.RoomId <= 0)
            return Json(new { success = false, message = "Dữ liệu yêu cầu không hợp lệ." });

        if (request.TotalRows < 3 || request.TotalRows > 30 || request.TotalCols < 4 || request.TotalCols > 40)
            return Json(new { success = false, message = "Kích thước ma trận không hợp lệ (Hàng: 3-30, Cột: 4-40)." });

        var room = await _context.ScreeningRooms
            .Include(r => r.Seats)
            .FirstOrDefaultAsync(r => r.RoomId == request.RoomId);

        if (room == null)
            return Json(new { success = false, message = "Không tìm thấy phòng chiếu." });

        var seatTypesMap = await _context.SeatTypes.ToDictionaryAsync(st => st.SeatTypeId);
        var occupiedCoords = new HashSet<(int Row, int Col)>();

        // Phân tích danh sách hành lang ngang và dọc
        var aisleRowSet = (request.AisleRows ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0)
            .Where(v => v > 0)
            .ToHashSet();

        var aisleColSet = (request.AisleCols ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0)
            .Where(v => v > 0)
            .ToHashSet();

        foreach (var s in request.Seats)
        {
            if (s.GridRow < 1 || s.GridRow > request.TotalRows)
                return Json(new { success = false, message = $"Ghế {s.RowLabel}{s.SeatNumber} vượt quá giới hạn hàng (1-{request.TotalRows})." });

            if (s.GridCol < 1 || s.GridCol + s.ColSpan - 1 > request.TotalCols)
                return Json(new { success = false, message = $"Ghế {s.RowLabel}{s.SeatNumber} vượt quá giới hạn cột (1-{request.TotalCols})." });

            // 1. Chặn ghế đặt trên hàng hành lang ngang
            if (aisleRowSet.Contains(s.GridRow))
            {
                return Json(new
                {
                    success = false,
                    errorCode = "AISLE_ROW_COLLISION",
                    message = $"Ghế {s.RowLabel}{s.SeatNumber} không thể đặt trên hàng hành lang ngang {s.GridRow}!"
                });
            }

            if (!seatTypesMap.TryGetValue(s.SeatTypeId, out var seatType))
                return Json(new { success = false, message = $"Loại ghế ID {s.SeatTypeId} không tồn tại trong hệ thống." });

            for (int c = s.GridCol; c < s.GridCol + s.ColSpan; c++)
            {
                // 2. Thuật toán Aisle Guard: Chặn ghế (đặc biệt ghế đôi ColSpan=2) đè lên hành lang dọc
                if (aisleColSet.Contains(c))
                {
                    var seatDesc = s.ColSpan > 1 ? "Ghế đôi (Sweetbox)" : "Ghế";
                    return Json(new
                    {
                        success = false,
                        errorCode = "AISLE_GUARD_VIOLATION",
                        message = $"Vi phạm quy tắc an toàn hành lang: {seatDesc} {s.RowLabel}{s.SeatNumber} tại Hàng {s.GridRow} đè lên cột hành lang dọc tại cột {c}!",
                        details = new { gridRow = s.GridRow, gridCol = s.GridCol, colSpan = s.ColSpan, conflictAisleCol = c }
                    });
                }

                if (occupiedCoords.Contains((s.GridRow, c)))
                {
                    return Json(new { success = false, message = $"Phát hiện trùng lặp tọa độ tại Hàng {s.GridRow}, Cột {c}!" });
                }
                occupiedCoords.Add((s.GridRow, c));
            }
        }

        using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            room.TotalRows = request.TotalRows;
            room.TotalCols = request.TotalCols;
            room.AisleRows = request.AisleRows;
            room.AisleCols = request.AisleCols;
            _context.ScreeningRooms.Update(room);

            var oldSeats = room.Seats.ToList();
            var oldSeatIds = oldSeats.Select(s => s.SeatId).ToList();

            var seatsWithTickets = await _context.Tickets
                .Where(t => oldSeatIds.Contains(t.SeatId))
                .Select(t => t.SeatId)
                .Distinct()
                .ToListAsync();

            var seatsWithTicketsSet = new HashSet<int>(seatsWithTickets);

            var futureShowtimes = await _context.Showtimes
                .Where(s => s.RoomId == room.RoomId && s.StartTime >= DateTime.UtcNow)
                .Select(s => s.ShowtimeId)
                .ToListAsync();

            var existingSeatMap = oldSeats.ToDictionary(s => (s.GridRow, s.GridCol));
            var newSeatList = new List<Seat>();

            foreach (var s in request.Seats)
            {
                var seatType = seatTypesMap[s.SeatTypeId];
                var legacyType = seatType.Code switch
                {
                    "VIP" => SeatTypeEnum.VIP,
                    "COUPLE" => SeatTypeEnum.Couple,
                    _ => SeatTypeEnum.Standard
                };

                if (existingSeatMap.TryGetValue((s.GridRow, s.GridCol), out var existing))
                {
                    existing.RowLabel = s.RowLabel;
                    existing.SeatNumber = s.SeatNumber;
                    existing.SeatTypeId = s.SeatTypeId;
                    existing.SeatTypeLegacy = legacyType;
                    existing.IsActive = s.IsActive;
                    _context.Seats.Update(existing);
                    newSeatList.Add(existing);
                    existingSeatMap.Remove((s.GridRow, s.GridCol));
                }
                else
                {
                    var newSeat = new Seat
                    {
                        RoomId = room.RoomId,
                        RowLabel = s.RowLabel,
                        SeatNumber = s.SeatNumber,
                        GridRow = s.GridRow,
                        GridCol = s.GridCol,
                        SeatTypeId = s.SeatTypeId,
                        SeatTypeLegacy = legacyType,
                        IsActive = s.IsActive
                    };
                    _context.Seats.Add(newSeat);
                    newSeatList.Add(newSeat);
                }
            }

            foreach (var remaining in existingSeatMap.Values)
            {
                if (seatsWithTicketsSet.Contains(remaining.SeatId))
                {
                    remaining.IsActive = false;
                    _context.Seats.Update(remaining);
                }
                else
                {
                    var unusedShowtimeSeats = await _context.ShowtimeSeats
                        .Where(ss => ss.SeatId == remaining.SeatId && ss.Status == ShowtimeSeatStatus.Available)
                        .ToListAsync();
                    _context.ShowtimeSeats.RemoveRange(unusedShowtimeSeats);
                    _context.Seats.Remove(remaining);
                }
            }

            await _context.SaveChangesAsync();

            if (futureShowtimes.Any())
            {
                var allActiveSeats = await _context.Seats
                    .Where(s => s.RoomId == room.RoomId && s.IsActive)
                    .ToListAsync();

                foreach (var showtimeId in futureShowtimes)
                {
                    var existingShowtimeSeats = await _context.ShowtimeSeats
                        .Where(ss => ss.ShowtimeId == showtimeId)
                        .Select(ss => ss.SeatId)
                        .ToListAsync();

                    var existingSet = new HashSet<int>(existingShowtimeSeats);
                    var missingSeats = allActiveSeats.Where(s => !existingSet.Contains(s.SeatId)).ToList();

                    foreach (var ms in missingSeats)
                    {
                        _context.ShowtimeSeats.Add(new ShowtimeSeat
                        {
                            ShowtimeId = showtimeId,
                            SeatId = ms.SeatId,
                            Status = ShowtimeSeatStatus.Available,
                            Version = 1
                        });
                    }
                }
                await _context.SaveChangesAsync();
            }

            await transaction.CommitAsync();

            return Json(new
            {
                success = true,
                message = $"✅ Lưu sơ đồ phòng \"{room.RoomName}\" thành công với {request.Seats.Count} ghế!",
                totalSeats = request.Seats.Count,
                capacity = room.Capacity
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            return Json(new { success = false, message = $"Lỗi khi lưu sơ đồ: {ex.Message}" });
        }
    }

    // ── Toggle Seat Maintenance (AJAX) ────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleSeatMaintenance(int seatId)
    {
        var seat = await _context.Seats.Include(s => s.SeatType).FirstOrDefaultAsync(s => s.SeatId == seatId);
        if (seat == null)
            return Json(new { success = false, message = "Không tìm thấy thông tin ghế." });

        seat.IsActive = !seat.IsActive;
        await _context.SaveChangesAsync();

        return Json(new
        {
            success = true,
            seatId = seat.SeatId,
            isActive = seat.IsActive,
            seatCode = seat.SeatCode,
            message = seat.IsActive 
                ? $"Ghế {seat.SeatCode} đã được kích hoạt lại sẵn sàng bán vé." 
                : $"Ghế {seat.SeatCode} đã chuyển sang chế độ BẢO TRÌ (tạm ngừng bán vé)."
        });
    }

    // ── Seat Types Configuration ──────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> SeatTypes()
    {
        var types = await _context.SeatTypes
            .AsNoTracking()
            .AsSplitQuery()
            .Include(st => st.Seats)
            .OrderBy(st => st.SeatTypeId)
            .ToListAsync();
        return View(types);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSeatType(int seatTypeId, string name, decimal surcharge, string colorCode, string? description)
    {
        var type = await _context.SeatTypes.FindAsync(seatTypeId);
        if (type == null) return NotFound();

        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "Tên loại ghế không được để trống.";
            return RedirectToAction(nameof(SeatTypes));
        }

        type.Name = name.Trim();
        type.Surcharge = surcharge >= 0 ? surcharge : type.Surcharge;
        type.ColorCode = !string.IsNullOrWhiteSpace(colorCode) ? colorCode.Trim() : type.ColorCode;
        type.Description = description?.Trim();

        await _context.SaveChangesAsync();
        TempData["Success"] = $"Cập nhật loại ghế \"{type.Name}\" thành công!";
        return RedirectToAction(nameof(SeatTypes));
    }

    // ── Create ────────────────────────────────────────────────────────────
    [HttpGet]
    public IActionResult Create() => View(new ScreeningRoomFormViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ScreeningRoomFormViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var room = new ScreeningRoom
        {
            RoomName    = model.RoomName,
            RoomType    = model.RoomType,
            TotalRows   = model.Rows > 0 ? model.Rows : 10,
            TotalCols   = model.SeatsPerRow > 0 ? model.SeatsPerRow : 16,
            Description = model.Description,
            IsActive    = model.IsActive
        };
        _context.ScreeningRooms.Add(room);
        await _context.SaveChangesAsync();

        // Auto-generate seats with 2D grid
        await GenerateSeatsAsync(room);

        TempData["Success"] = $"Tạo phòng \"{room.RoomName}\" thành công với {room.Capacity} ghế!";
        return RedirectToAction(nameof(Index));
    }

    // ── Edit ──────────────────────────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        return View(new ScreeningRoomFormViewModel
        {
            RoomId      = room.RoomId,
            RoomName    = room.RoomName,
            RoomType    = room.RoomType,
            Rows        = room.TotalRows,
            SeatsPerRow = room.TotalCols,
            Description = room.Description,
            IsActive    = room.IsActive
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, ScreeningRoomFormViewModel model)
    {
        if (id != model.RoomId) return BadRequest();
        if (!ModelState.IsValid) return View(model);

        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        bool layoutChanged = room.TotalRows != model.Rows || room.TotalCols != model.SeatsPerRow;

        room.RoomName    = model.RoomName;
        room.RoomType    = model.RoomType;
        room.TotalRows   = model.Rows;
        room.TotalCols   = model.SeatsPerRow;
        room.Description = model.Description;
        room.IsActive    = model.IsActive;

        _context.Update(room);
        await _context.SaveChangesAsync();

        // Regenerate seats if layout changed
        if (layoutChanged)
        {
            var oldSeats = _context.Seats.Where(s => s.RoomId == id);
            _context.Seats.RemoveRange(oldSeats);
            await _context.SaveChangesAsync();
            await GenerateSeatsAsync(room);
            TempData["Success"] = $"Cập nhật phòng \"{room.RoomName}\" thành công. Sơ đồ 2D lưới đã được tạo lại!";
        }
        else
        {
            TempData["Success"] = $"Cập nhật phòng \"{room.RoomName}\" thành công!";
        }

        return RedirectToAction(nameof(Index));
    }

    // ── Delete (soft) ─────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        room.IsActive = false;
        _context.Update(room);
        await _context.SaveChangesAsync();

        TempData["Success"] = $"Đã vô hiệu hóa phòng \"{room.RoomName}\"!";
        return RedirectToAction(nameof(Index));
    }

    // ── Helper: Generate seats with 2D Grid aisles & types (Non-overflowing) ──
    private async Task GenerateSeatsAsync(ScreeningRoom room)
    {
        var standardType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "STANDARD");
        var vipType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "VIP");
        var coupleType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "COUPLE");

        int totalRows = room.TotalRows > 0 ? room.TotalRows : 10;
        int totalCols = room.TotalCols > 0 ? room.TotalCols : 16;

        room.TotalRows = totalRows;
        room.TotalCols = totalCols;

        var seats = new List<Seat>();
        var horizontalAisles = new HashSet<int>();
        var verticalAisles = new HashSet<int>();

        // Cấu hình đa hành lang mẫu theo kích thước phòng
        if (totalRows >= 6) horizontalAisles.Add(4);
        if (totalCols >= 10) verticalAisles.Add(4);
        if (totalCols >= 14) verticalAisles.Add(totalCols - 3);

        // Phân tách các block cột độc lập ngăn cách bởi hành lang dọc
        var colBlocks = GetColumnBlocks(totalCols, verticalAisles);

        int rowCharIndex = 0;
        for (int r = 1; r <= totalRows; r++)
        {
            if (horizontalAisles.Contains(r)) continue; // Bỏ qua hàng hành lang ngang

            char rowLetter = (char)('A' + (rowCharIndex++));
            if (rowLetter == 'I') rowLetter = 'J';
            if (rowLetter == 'O') rowLetter = 'P';

            if (r == totalRows && coupleType != null)
            {
                // Hàng cuối: Ghế Couple (ColSpan = 2) xếp gọn trong từng block, TUYỆT ĐỐI không lấn hành lang
                int coupleSeatNum = 1;
                foreach (var block in colBlocks)
                {
                    for (int c = block.StartCol; c + 1 <= block.EndCol; c += 2)
                    {
                        seats.Add(new Seat
                        {
                            RoomId = room.RoomId,
                            RowLabel = rowLetter.ToString(),
                            SeatNumber = coupleSeatNum++,
                            GridRow = r,
                            GridCol = c,
                            SeatTypeId = coupleType.SeatTypeId,
                            SeatTypeLegacy = SeatTypeEnum.Couple,
                            IsActive = true
                        });
                    }
                }
            }
            else
            {
                // Ghế Standard / VIP
                bool isVip = r > (totalRows / 2);
                var currentType = isVip ? vipType : standardType;
                var currentTypeEnum = isVip ? SeatTypeEnum.VIP : SeatTypeEnum.Standard;
                int seatNum = 1;

                foreach (var block in colBlocks)
                {
                    for (int c = block.StartCol; c <= block.EndCol; c++)
                    {
                        seats.Add(new Seat
                        {
                            RoomId = room.RoomId,
                            RowLabel = rowLetter.ToString(),
                            SeatNumber = seatNum++,
                            GridRow = r,
                            GridCol = c,
                            SeatTypeId = currentType?.SeatTypeId,
                            SeatTypeLegacy = currentTypeEnum,
                            IsActive = true
                        });
                    }
                }
            }
        }

        _context.Seats.AddRange(seats);
        await _context.SaveChangesAsync();
    }

    public static List<(int StartCol, int EndCol)> GetColumnBlocks(int totalCols, HashSet<int> verticalAisles)
    {
        var blocks = new List<(int StartCol, int EndCol)>();
        int? blockStart = null;

        for (int c = 1; c <= totalCols; c++)
        {
            bool isAisle = verticalAisles.Contains(c);
            if (!isAisle)
            {
                if (!blockStart.HasValue) blockStart = c;
            }
            else
            {
                if (blockStart.HasValue)
                {
                    blocks.Add((blockStart.Value, c - 1));
                    blockStart = null;
                }
            }
        }

        if (blockStart.HasValue)
        {
            blocks.Add((blockStart.Value, totalCols));
        }

        return blocks;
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
// [v1-draft-451] Legacy helper scheduled for cleanup
// [v1-draft-452] Legacy helper scheduled for cleanup
// [v1-draft-453] Legacy helper scheduled for cleanup
// [v1-draft-454] Legacy helper scheduled for cleanup
// [v1-draft-455] Legacy helper scheduled for cleanup
// [v1-draft-456] Legacy helper scheduled for cleanup
// [v1-draft-457] Legacy helper scheduled for cleanup
// [v1-draft-458] Legacy helper scheduled for cleanup
// [v1-draft-459] Legacy helper scheduled for cleanup
// [v1-draft-460] Legacy helper scheduled for cleanup
// [v1-draft-461] Legacy helper scheduled for cleanup
// [v1-draft-462] Legacy helper scheduled for cleanup
// [v1-draft-463] Legacy helper scheduled for cleanup
// [v1-draft-464] Legacy helper scheduled for cleanup
// [v1-draft-465] Legacy helper scheduled for cleanup
// [v1-draft-466] Legacy helper scheduled for cleanup
// [v1-draft-467] Legacy helper scheduled for cleanup
// [v1-draft-468] Legacy helper scheduled for cleanup
// [v1-draft-469] Legacy helper scheduled for cleanup
// [v1-draft-470] Legacy helper scheduled for cleanup
// [v1-draft-471] Legacy helper scheduled for cleanup
// [v1-draft-472] Legacy helper scheduled for cleanup
// [v1-draft-473] Legacy helper scheduled for cleanup
// [v1-draft-474] Legacy helper scheduled for cleanup
// [v1-draft-475] Legacy helper scheduled for cleanup
// [v1-draft-476] Legacy helper scheduled for cleanup
// [v1-draft-477] Legacy helper scheduled for cleanup
// [v1-draft-478] Legacy helper scheduled for cleanup
// [v1-draft-479] Legacy helper scheduled for cleanup
// [v1-draft-480] Legacy helper scheduled for cleanup
// [v1-draft-481] Legacy helper scheduled for cleanup
// [v1-draft-482] Legacy helper scheduled for cleanup
// [v1-draft-483] Legacy helper scheduled for cleanup
// [v1-draft-484] Legacy helper scheduled for cleanup
// [v1-draft-485] Legacy helper scheduled for cleanup
// [v1-draft-486] Legacy helper scheduled for cleanup
// [v1-draft-487] Legacy helper scheduled for cleanup
// [v1-draft-488] Legacy helper scheduled for cleanup
// [v1-draft-489] Legacy helper scheduled for cleanup
// [v1-draft-490] Legacy helper scheduled for cleanup
// [v1-draft-491] Legacy helper scheduled for cleanup
// [v1-draft-492] Legacy helper scheduled for cleanup
// [v1-draft-493] Legacy helper scheduled for cleanup
// [v1-draft-494] Legacy helper scheduled for cleanup
// [v1-draft-495] Legacy helper scheduled for cleanup
// [v1-draft-496] Legacy helper scheduled for cleanup
// [v1-draft-497] Legacy helper scheduled for cleanup
// [v1-draft-498] Legacy helper scheduled for cleanup
// [v1-draft-499] Legacy helper scheduled for cleanup
// [v1-draft-500] Legacy helper scheduled for cleanup

using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using CineManagement.Models;

namespace CineManagement.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    // ── CHUẨN KIẾN TRÚC RẠP CHIẾU PHIM DOANH NGHIỆP (Cinemas, Outbox, 10 Core Tables) ──
    // 0. cinemas (Chuỗi cụm rạp thuộc hãng)
    public DbSet<Cinema> Cinemas { get; set; }
    // 1. movies
    public DbSet<Movie> Movies { get; set; }
    // 2. auditoriums (screening_rooms)
    public DbSet<ScreeningRoom> ScreeningRooms { get; set; }
    // 3. seat_types
    public DbSet<SeatType> SeatTypes { get; set; }
    // 4. seats
    public DbSet<Seat> Seats { get; set; }
    // 5. showtimes
    public DbSet<Showtime> Showtimes { get; set; }
    // 6. showtime_seats
    public DbSet<ShowtimeSeat> ShowtimeSeats { get; set; }
    // 7. bookings
    public DbSet<Booking> Bookings { get; set; }
    // 8. tickets
    public DbSet<Ticket> Tickets { get; set; }
    // 9. concessions & booking_concessions
    public DbSet<FoodItem> FoodItems { get; set; }
    public DbSet<BookingConcession> BookingConcessions { get; set; }
    // 10. payments
    public DbSet<Payment> Payments { get; set; }
    // 11. outbox_messages (Transactional Outbox Pattern)
    public DbSet<OutboxMessage> OutboxMessages { get; set; }

    // ── CÁC BẢNG BỔ TRỢ NGHIỆP VỤ ───────────────────────────────────────────
    public DbSet<Genre> Genres { get; set; }
    public DbSet<Staff> Staffs { get; set; }
    public DbSet<Voucher> Vouchers { get; set; }
    public DbSet<Review> Reviews { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // ── Cinema (cinemas) ────────────────────────────────────────────────
        builder.Entity<Cinema>()
            .HasKey(c => c.CinemaId);
        builder.Entity<Cinema>()
            .HasIndex(c => c.Code)
            .IsUnique();

        // ── OutboxMessage (outboxmessages) ──────────────────────────────────
        builder.Entity<OutboxMessage>()
            .HasKey(o => o.Id);
        builder.Entity<OutboxMessage>()
            .HasIndex(o => new { o.ProcessedAt, o.RetryCount, o.NextAttemptAt })
            .HasDatabaseName("IX_outboxmessages_ProcessedAt_RetryCount_NextAttemptAt");

        // ── Staff -> User (1-1) ─────────────────────────────────────────────
        builder.Entity<Staff>()
            .HasOne(s => s.User)
            .WithOne(u => u.Staff)
            .HasForeignKey<Staff>(s => s.UserId);

        // ── Movie -> Genre (N-1) ────────────────────────────────────────────
        builder.Entity<Movie>()
            .HasOne(m => m.Genre)
            .WithMany(g => g.Movies)
            .HasForeignKey(m => m.GenreId)
            .OnDelete(DeleteBehavior.SetNull);

        // ── ScreeningRoom (auditoriums) & Cinema (N-1) ──────────────────────
        builder.Entity<ScreeningRoom>()
            .HasKey(r => r.RoomId);
        builder.Entity<ScreeningRoom>()
            .HasOne(r => r.Cinema)
            .WithMany(c => c.ScreeningRooms)
            .HasForeignKey(r => r.CinemaId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.Entity<ScreeningRoom>().Ignore(r => r.Capacity);

        // ── SeatType (seat_types) ───────────────────────────────────────────
        builder.Entity<SeatType>()
            .HasKey(st => st.SeatTypeId);
        builder.Entity<SeatType>()
            .HasIndex(st => st.Code)
            .IsUnique();
        builder.Entity<SeatType>()
            .Property(st => st.Surcharge)
            .HasPrecision(18, 2);

        // ── Seat (seats) ────────────────────────────────────────────────────
        builder.Entity<Seat>()
            .HasOne(s => s.Room)
            .WithMany(r => r.Seats)
            .HasForeignKey(s => s.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Seat>()
            .HasOne(s => s.SeatType)
            .WithMany(st => st.Seats)
            .HasForeignKey(s => s.SeatTypeId)
            .OnDelete(DeleteBehavior.SetNull);

        // Unique index: Mỗi phòng chiếu chỉ có 1 ghế tại tọa độ lưới (GridRow, GridCol)
        builder.Entity<Seat>()
            .HasIndex(s => new { s.RoomId, s.GridRow, s.GridCol })
            .IsUnique();

        builder.Entity<Seat>().Ignore(s => s.SeatCode);

        // ── Showtime (showtimes) ────────────────────────────────────────────
        builder.Entity<Showtime>()
            .HasOne(st => st.Movie)
            .WithMany(m => m.Showtimes)
            .HasForeignKey(st => st.MovieId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Showtime>()
            .HasOne(st => st.Room)
            .WithMany(r => r.Showtimes)
            .HasForeignKey(st => st.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Showtime>()
            .Property(s => s.TicketPrice)
            .HasPrecision(18, 2);

        builder.Entity<Showtime>()
            .HasIndex(s => new { s.MovieId, s.Status, s.StartTime })
            .HasDatabaseName("IX_showtimes_MovieId_Status_StartTime");

        builder.Entity<Showtime>()
            .HasIndex(s => new { s.RoomId, s.StartTime })
            .HasDatabaseName("IX_showtimes_RoomId_StartTime");

        // ── ShowtimeSeat (showtime_seats) ───────────────────────────────────
        builder.Entity<ShowtimeSeat>()
            .HasKey(ss => ss.ShowtimeSeatId);

        builder.Entity<ShowtimeSeat>()
            .HasOne(ss => ss.Showtime)
            .WithMany(st => st.ShowtimeSeats)
            .HasForeignKey(ss => ss.ShowtimeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<ShowtimeSeat>()
            .HasOne(ss => ss.Seat)
            .WithMany(s => s.ShowtimeSeats)
            .HasForeignKey(ss => ss.SeatId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<ShowtimeSeat>()
            .HasOne(ss => ss.SeatType)
            .WithMany(st => st.ShowtimeSeats)
            .HasForeignKey(ss => ss.SeatTypeId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<ShowtimeSeat>()
            .HasOne(ss => ss.HeldByUser)
            .WithMany()
            .HasForeignKey(ss => ss.HeldByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        // Unique index: Mỗi ghế chỉ xuất hiện 1 lần trong 1 suất chiếu
        builder.Entity<ShowtimeSeat>()
            .HasIndex(ss => new { ss.ShowtimeId, ss.SeatId })
            .IsUnique();

        builder.Entity<ShowtimeSeat>()
            .HasIndex(ss => new { ss.Status, ss.HoldExpiresAt })
            .HasDatabaseName("IX_showtimeseats_Status_HoldExpiresAt");

        builder.Entity<ShowtimeSeat>()
            .HasIndex(ss => new { ss.ShowtimeId, ss.Status, ss.HeldByUserId })
            .HasDatabaseName("IX_showtimeseats_ShowtimeId_Status_HeldByUserId");

        builder.Entity<ShowtimeSeat>()
            .Property(ss => ss.Price)
            .HasPrecision(18, 2);

        // ── Booking (bookings) ──────────────────────────────────────────────
        builder.Entity<Booking>()
            .HasOne(b => b.User)
            .WithMany(u => u.Bookings)
            .HasForeignKey(b => b.UserId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Booking>()
            .HasOne(b => b.SoldByStaff)
            .WithMany()
            .HasForeignKey(b => b.SoldByStaffId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Booking>()
            .HasOne(b => b.Showtime)
            .WithMany(st => st.Bookings)
            .HasForeignKey(b => b.ShowtimeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Booking>()
            .HasIndex(b => b.BookingCode)
            .IsUnique();

        builder.Entity<Booking>()
            .HasIndex(b => new { b.UserId, b.ShowtimeId, b.Status })
            .HasDatabaseName("IX_bookings_UserId_ShowtimeId_Status");

        builder.Entity<Booking>()
            .HasIndex(b => new { b.UserId, b.BookingTime })
            .HasDatabaseName("IX_bookings_UserId_BookingTime");

        builder.Entity<Booking>()
            .HasIndex(b => new { b.Status, b.BookingTime })
            .HasDatabaseName("IX_bookings_Status_BookingTime");

        builder.Entity<Booking>()
            .HasIndex(b => new { b.BookingCode, b.Status })
            .HasDatabaseName("IX_bookings_BookingCode_Status");

        builder.Entity<Booking>()
            .HasOne(b => b.Voucher)
            .WithMany(v => v.Bookings)
            .HasForeignKey(b => b.VoucherId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Booking>().Property(b => b.TicketAmount).HasPrecision(18, 2);
        builder.Entity<Booking>().Property(b => b.FnBAmount).HasPrecision(18, 2);
        builder.Entity<Booking>().Property(b => b.TotalAmount).HasPrecision(18, 2);
        builder.Entity<Booking>().Property(b => b.DiscountAmount).HasPrecision(18, 2);
        builder.Entity<Booking>().Property(b => b.FinalAmount).HasPrecision(18, 2);

        // ── Ticket (tickets) ────────────────────────────────────────────────
        builder.Entity<Ticket>()
            .HasOne(t => t.Booking)
            .WithMany(b => b.Tickets)
            .HasForeignKey(t => t.BookingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Ticket>()
            .HasOne(t => t.Showtime)
            .WithMany(st => st.Tickets)
            .HasForeignKey(t => t.ShowtimeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Ticket>()
            .HasOne(t => t.Seat)
            .WithMany(s => s.Tickets)
            .HasForeignKey(t => t.SeatId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Ticket>()
            .HasOne(t => t.ShowtimeSeat)
            .WithMany(ss => ss.Tickets)
            .HasForeignKey(t => t.ShowtimeSeatId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Ticket>()
            .HasOne(t => t.CheckedInBy)
            .WithMany()
            .HasForeignKey(t => t.CheckedInByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Ticket>()
            .HasOne(t => t.PrintedBy)
            .WithMany()
            .HasForeignKey(t => t.PrintedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Ticket>()
            .HasIndex(t => t.TicketCode)
            .IsUnique();

        builder.Entity<Ticket>()
            .HasIndex(t => new { t.BookingId, t.SeatId })
            .IsUnique();

        builder.Entity<Ticket>()
            .HasIndex(t => new { t.ShowtimeId, t.SeatId });

        builder.Entity<Ticket>().Property(t => t.UnitPrice).HasPrecision(18, 2);

        // ── FoodItem & BookingConcession (concessions) ───────────────────────
        builder.Entity<FoodItem>().Property(f => f.Price).HasPrecision(18, 2);

        builder.Entity<BookingConcession>()
            .HasKey(bc => bc.BookingConcessionId);

        builder.Entity<BookingConcession>()
            .HasOne(bc => bc.Booking)
            .WithMany(b => b.BookingConcessions)
            .HasForeignKey(bc => bc.BookingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<BookingConcession>()
            .HasOne(bc => bc.FoodItem)
            .WithMany(f => f.BookingConcessions)
            .HasForeignKey(bc => bc.FoodItemId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<BookingConcession>().Property(bc => bc.UnitPrice).HasPrecision(18, 2);
        builder.Entity<BookingConcession>().Ignore(bc => bc.SubTotal);

        // ── Payment (payments) ──────────────────────────────────────────────
        builder.Entity<Payment>()
            .HasKey(p => p.PaymentId);

        builder.Entity<Payment>()
            .HasOne(p => p.Booking)
            .WithMany(b => b.Payments)
            .HasForeignKey(p => p.BookingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Payment>()
            .Property(p => p.Amount)
            .HasPrecision(18, 2);

        builder.Entity<Payment>()
            .HasIndex(p => p.TransactionCode);

        // ── Voucher & Review ────────────────────────────────────────────────
        builder.Entity<Voucher>()
            .HasIndex(v => v.Code)
            .IsUnique();

        builder.Entity<Voucher>().Property(v => v.DiscountPercent).HasPrecision(5, 2);
        builder.Entity<Voucher>().Property(v => v.DiscountAmount).HasPrecision(18, 2);
        builder.Entity<Voucher>().Property(v => v.MinOrderAmount).HasPrecision(18, 2);

        builder.Entity<Review>()
            .HasOne(r => r.Movie)
            .WithMany(m => m.Reviews)
            .HasForeignKey(r => r.MovieId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Review>()
            .HasOne(r => r.User)
            .WithMany(u => u.Reviews)
            .HasForeignKey(r => r.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Review>()
            .HasIndex(r => new { r.UserId, r.MovieId })
            .IsUnique();

        builder.Entity<Movie>().Property(m => m.Rating).HasPrecision(3, 1);
        builder.Entity<Staff>().Property(s => s.Salary).HasPrecision(18, 2);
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

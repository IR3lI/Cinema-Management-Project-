using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using CineManagement.Models;

namespace CineManagement.Data;

public static class SeedData
{
    private static async Task<HashSet<string>> GetExistingTableNamesAsync(ApplicationDbContext context)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!context.Database.IsRelational())
            return set;

        var conn = context.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
            await conn.OpenAsync();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE();";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                set.Add(reader.GetString(0));
            }
        }
        finally
        {
            if (shouldClose)
                await conn.CloseAsync();
        }
        return set;
    }

    private static string ResolveTableName(
        HashSet<string> existingTables,
        ApplicationDbContext context,
        Type entityType,
        string fallbackName)
    {
        var efName = context.Model.FindEntityType(entityType)?.GetTableName();
        if (!string.IsNullOrEmpty(efName) && existingTables.Contains(efName))
            return efName;
        if (existingTables.Contains(fallbackName))
            return fallbackName;
        var caseInsensitive = existingTables.FirstOrDefault(t =>
            string.Equals(t, efName ?? fallbackName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, fallbackName, StringComparison.OrdinalIgnoreCase));
        return caseInsensitive ?? efName ?? fallbackName;
    }

    private static async Task<string?> GetUserIdModifySqlAsync(ApplicationDbContext context, string bookingsTable)
    {
        if (!context.Database.IsRelational())
            return null;

        var conn = context.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
            await conn.OpenAsync();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COLUMN_TYPE, CHARACTER_SET_NAME, COLLATION_NAME, IS_NULLABLE
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tbl AND COLUMN_NAME = 'UserId'
                LIMIT 1;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@tbl";
            p.Value = bookingsTable;
            cmd.Parameters.Add(p);

            using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return null;

            var colType = reader.GetString(0);
            var charset = reader.IsDBNull(1) ? null : reader.GetString(1);
            var collation = reader.IsDBNull(2) ? null : reader.GetString(2);
            var isNullable = reader.GetString(3);
            if (string.Equals(isNullable, "YES", StringComparison.OrdinalIgnoreCase))
                return null;

            var csClause = !string.IsNullOrEmpty(charset) ? $" CHARACTER SET {charset}" : "";
            var colClause = !string.IsNullOrEmpty(collation) ? $" COLLATE {collation}" : "";
            return $"ALTER TABLE `{bookingsTable}` MODIFY COLUMN `UserId` {colType}{csClause}{colClause} NULL;";
        }
        finally
        {
            if (shouldClose)
                await conn.CloseAsync();
        }
    }

    public static async Task InitializeAsync(IServiceProvider serviceProvider)
    {
        var roleManager = serviceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var userManager = serviceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var context = serviceProvider.GetRequiredService<ApplicationDbContext>();

        await context.Database.EnsureCreatedAsync();

        // ── Resolve actual table casing (Linux MariaDB is case-sensitive: Bookings vs bookings) ──
        var existingTables = await GetExistingTableNamesAsync(context);
        var cinemasTable = ResolveTableName(existingTables, context, typeof(Cinema), "Cinemas");
        var outboxTable = ResolveTableName(existingTables, context, typeof(OutboxMessage), "OutboxMessages");
        var roomsTable = ResolveTableName(existingTables, context, typeof(ScreeningRoom), "ScreeningRooms");
        var moviesTable = ResolveTableName(existingTables, context, typeof(Movie), "Movies");
        var ticketsTable = ResolveTableName(existingTables, context, typeof(Ticket), "Tickets");
        var bookingsTable = ResolveTableName(existingTables, context, typeof(Booking), "Bookings");
        var showtimeSeatsTable = ResolveTableName(existingTables, context, typeof(ShowtimeSeat), "ShowtimeSeats");
        var showtimesTable = ResolveTableName(existingTables, context, typeof(Showtime), "Showtimes");

        // ── Tự động nâng cấp Schema MariaDB cho Cinemas, OutboxMessages, Movies & Tickets ──
        var ddlList = new List<string>
        {
            $@"CREATE TABLE IF NOT EXISTS `{cinemasTable}` (
                `CinemaId` int NOT NULL AUTO_INCREMENT,
                `Code` varchar(30) NOT NULL,
                `Name` varchar(150) NOT NULL,
                `Address` varchar(300) NOT NULL,
                `City` varchar(100) NOT NULL,
                `Hotline` varchar(30) NULL,
                `Email` varchar(150) NULL,
                `ImageUrl` varchar(500) NULL,
                `Description` varchar(1000) NULL,
                `IsActive` tinyint(1) NOT NULL DEFAULT 1,
                `CreatedAt` datetime(6) NOT NULL,
                PRIMARY KEY (`CinemaId`),
                UNIQUE INDEX `IX_cinemas_Code` (`Code`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;",

            $@"CREATE TABLE IF NOT EXISTS `{outboxTable}` (
                `Id` int NOT NULL AUTO_INCREMENT,
                `Type` varchar(100) NOT NULL,
                `Payload` longtext NOT NULL,
                `CreatedAt` datetime(6) NOT NULL,
                `ProcessedAt` datetime(6) NULL,
                `RetryCount` int NOT NULL DEFAULT 0,
                `MaxRetries` int NOT NULL DEFAULT 3,
                `LastError` varchar(2000) NULL,
                `NextAttemptAt` datetime(6) NULL,
                PRIMARY KEY (`Id`),
                INDEX `IX_outboxmessages_ProcessedAt_RetryCount_NextAttemptAt` (`ProcessedAt`, `RetryCount`, `NextAttemptAt`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;",

            $"ALTER TABLE `{roomsTable}` ADD COLUMN IF NOT EXISTS `CinemaId` int NULL;",
            $"ALTER TABLE `{roomsTable}` ADD COLUMN IF NOT EXISTS `AisleRows` varchar(255) NULL;",
            $"ALTER TABLE `{roomsTable}` ADD COLUMN IF NOT EXISTS `AisleCols` varchar(255) NULL;",
            $"ALTER TABLE `{moviesTable}` ADD COLUMN IF NOT EXISTS `Country` varchar(100) NULL DEFAULT 'Mỹ';",
            $"ALTER TABLE `{moviesTable}` ADD COLUMN IF NOT EXISTS `Format` varchar(50) NULL DEFAULT '2D';",
            $"ALTER TABLE `{moviesTable}` ADD COLUMN IF NOT EXISTS `SubtitleType` varchar(100) NULL DEFAULT 'Phụ đề Việt';",
            $"ALTER TABLE `{ticketsTable}` ADD COLUMN IF NOT EXISTS `IsPrinted` tinyint(1) NOT NULL DEFAULT 0;",
            $"ALTER TABLE `{ticketsTable}` ADD COLUMN IF NOT EXISTS `PrintedAt` datetime(6) NULL;",
            $"ALTER TABLE `{ticketsTable}` ADD COLUMN IF NOT EXISTS `PrintedByUserId` varchar(450) NULL;",
            $"ALTER TABLE `{ticketsTable}` ADD COLUMN IF NOT EXISTS `ThermalReceiptCode` varchar(50) NULL;",
            $"ALTER TABLE `{outboxTable}` ADD COLUMN IF NOT EXISTS `NextAttemptAt` datetime(6) NULL;",
            $"ALTER TABLE `{bookingsTable}` ADD COLUMN IF NOT EXISTS `SoldByStaffId` varchar(450) NULL;",
            $"CREATE INDEX IF NOT EXISTS `IX_outboxmessages_ProcessedAt_RetryCount_NextAttemptAt` ON `{outboxTable}` (`ProcessedAt`, `RetryCount`, `NextAttemptAt`);",
            $"CREATE INDEX IF NOT EXISTS `IX_showtimeseats_Status_HoldExpiresAt` ON `{showtimeSeatsTable}` (`Status`, `HoldExpiresAt`);",
            $"CREATE INDEX IF NOT EXISTS `IX_showtimeseats_ShowtimeId_Status_HeldByUserId` ON `{showtimeSeatsTable}` (`ShowtimeId`, `Status`, `HeldByUserId`);",
            $"CREATE INDEX IF NOT EXISTS `IX_bookings_UserId_ShowtimeId_Status` ON `{bookingsTable}` (`UserId`, `ShowtimeId`, `Status`);",
            $"CREATE INDEX IF NOT EXISTS `IX_bookings_UserId_BookingTime` ON `{bookingsTable}` (`UserId`, `BookingTime`);",
            $"CREATE INDEX IF NOT EXISTS `IX_bookings_Status_BookingTime` ON `{bookingsTable}` (`Status`, `BookingTime`);",
            $"CREATE INDEX IF NOT EXISTS `IX_bookings_BookingCode_Status` ON `{bookingsTable}` (`BookingCode`, `Status`);",
            $"CREATE INDEX IF NOT EXISTS `IX_showtimes_MovieId_Status_StartTime` ON `{showtimesTable}` (`MovieId`, `Status`, `StartTime`);",
            $"CREATE INDEX IF NOT EXISTS `IX_showtimes_RoomId_StartTime` ON `{showtimesTable}` (`RoomId`, `StartTime`);"
        };

        var modifyUserIdSql = await GetUserIdModifySqlAsync(context, bookingsTable);
        if (!string.IsNullOrEmpty(modifyUserIdSql))
            ddlList.Insert(ddlList.Count - 9, modifyUserIdSql);

        foreach (var sql in ddlList)
        {
            try
            {
                await context.Database.ExecuteSqlRawAsync(sql);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SeedData DDL] {ex.Message} | SQL: {sql.Split('\n')[0]}");
            }
        }

        // ── Roles ──────────────────────────────────────────────
        string[] roles = { "Admin", "Staff", "Customer" };
        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole(role));
        }

        // ── Default Admin account ──────────────────────────────
        const string adminEmail = "admin@cinema.com";
        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        if (adminUser == null)
        {
            adminUser = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                FullName = "Quản trị viên",
                EmailConfirmed = true,
                IsActive = true,
                CreatedAt = DateTime.Now
            };
            var result = await userManager.CreateAsync(adminUser, "Admin@123");
            if (result.Succeeded)
                await userManager.AddToRoleAsync(adminUser, "Admin");
        }

        // ── Seed Cinema Staff Members (Sprint 2 / Team) ──────────
        var staffSeeds = new[]
        {
            new {
                Email = "staff@cinema.com",
                FullName = "Đặng Hoàng Long",
                Phone = "0912111222",
                Position = "Thu ngân quầy vé",
                Department = "Quầy vé (Box Office)",
                Salary = 8500000m,
                DaysAgo = 180,
                Notes = "Phụ trách quầy vé và thanh toán trực tiếp tại sảnh rạp."
            },
            new {
                Email = "staff2@cinema.com",
                FullName = "Lê Thị Hương",
                Phone = "0988222333",
                Position = "Nhân viên soát vé chính",
                Department = "Soát vé & Phòng chiếu",
                Salary = 8800000m,
                DaysAgo = 120,
                Notes = "Phụ trách kiểm tra mã QR vé và hướng dẫn khán giả vào phòng chiếu."
            },
            new {
                Email = "staff.nguyenan@cinema.com",
                FullName = "Nguyễn Văn An",
                Phone = "0903333444",
                Position = "Trưởng ca vận hành (Shift Supervisor)",
                Department = "Quản lý ca trực",
                Salary = 14500000m,
                DaysAgo = 365,
                Notes = "Điều phối toàn bộ hoạt động của ca trực tại rạp CineStar."
            },
            new {
                Email = "staff.phamduyen@cinema.com",
                FullName = "Phạm Thị Duyên",
                Phone = "0974444555",
                Position = "Trưởng quầy F&B (F&B Lead)",
                Department = "Dịch vụ F&B",
                Salary = 9800000m,
                DaysAgo = 210,
                Notes = "Quản lý tồn kho bắp nước và chất lượng phục vụ combo tại quầy bar."
            },
            new {
                Email = "staff.hoangduc@cinema.com",
                FullName = "Hoàng Minh Đức",
                Phone = "0965555666",
                Position = "Kỹ thuật viên phòng chiếu",
                Department = "Kỹ thuật & Chiếu phim",
                Salary = 11500000m,
                DaysAgo = 250,
                Notes = "Vận hành máy chiếu IMAX, Laser 4K và hệ thống âm thanh Dolby Atmos."
            },
            new {
                Email = "staff.vumai@cinema.com",
                FullName = "Vũ Thị Mai",
                Phone = "0936666777",
                Position = "Chuyên viên chăm sóc khách hàng",
                Department = "Chăm sóc khách hàng",
                Salary = 9000000m,
                DaysAgo = 90,
                Notes = "Giải đáp thắc mắc khách hàng, hỗ trợ thành viên và tiếp nhận phản hồi."
            },
            new {
                Email = "staff.trankhang@cinema.com",
                FullName = "Trần Gia Khang",
                Phone = "0917777888",
                Position = "Nhân viên soát vé ca tối",
                Department = "Soát vé & Phòng chiếu",
                Salary = 8200000m,
                DaysAgo = 60,
                Notes = "Hỗ trợ quét mã QR vào phòng chiếu các suất chiếu cao điểm buổi tối."
            },
            new {
                Email = "staff.bichtram@cinema.com",
                FullName = "Bùi Bích Trâm",
                Phone = "0989999000",
                Position = "Thu ngân F&B & Pha chế",
                Department = "Dịch vụ F&B",
                Salary = 8200000m,
                DaysAgo = 45,
                Notes = "Phục vụ bắp nước, combo và nước ngọt tươi tại quầy sảnh chính."
            }
        };

        foreach (var s in staffSeeds)
        {
            var user = await userManager.FindByEmailAsync(s.Email);
            if (user == null)
            {
                user = new ApplicationUser
                {
                    UserName       = s.Email,
                    Email          = s.Email,
                    FullName       = s.FullName,
                    PhoneNumber    = s.Phone,
                    EmailConfirmed = true,
                    IsActive       = true,
                    CreatedAt      = DateTime.Now.AddDays(-s.DaysAgo)
                };
                var createRes = await userManager.CreateAsync(user, "Staff@123");
                if (createRes.Succeeded)
                {
                    await userManager.AddToRoleAsync(user, "Staff");
                }
            }
            else
            {
                user.FullName = s.FullName;
                user.PhoneNumber = s.Phone;
                await userManager.UpdateAsync(user);
                if (!await userManager.IsInRoleAsync(user, "Staff"))
                {
                    await userManager.AddToRoleAsync(user, "Staff");
                }
            }

            var staffRecord = await context.Staffs.FirstOrDefaultAsync(st => st.UserId == user.Id);
            if (staffRecord == null)
            {
                context.Staffs.Add(new Staff
                {
                    UserId     = user.Id,
                    Position   = s.Position,
                    Department = s.Department,
                    HireDate   = DateTime.Today.AddDays(-s.DaysAgo),
                    Salary     = s.Salary,
                    Notes      = s.Notes,
                    IsActive   = true
                });
                await context.SaveChangesAsync();
            }
            else
            {
                staffRecord.Position = s.Position;
                staffRecord.Department = s.Department;
                staffRecord.Salary = s.Salary;
                staffRecord.Notes = s.Notes;
                context.Staffs.Update(staffRecord);
                await context.SaveChangesAsync();
            }
        }

        // ── Test Customer account ───────────────────────────────
        const string customerEmail = "customer@cinema.com";
        var customerUser = await userManager.FindByEmailAsync(customerEmail);
        if (customerUser == null)
        {
            customerUser = new ApplicationUser
            {
                UserName    = customerEmail,
                Email       = customerEmail,
                FullName    = "Khách hàng Test",
                EmailConfirmed = true,
                IsActive    = true,
                CreatedAt   = DateTime.Now
            };
            var result = await userManager.CreateAsync(customerUser, "Customer@123");
            if (result.Succeeded)
                await userManager.AddToRoleAsync(customerUser, "Customer");
        }

        // ── Additional Customer accounts for demo history & reviews ───
        var customerAccounts = new[]
        {
            ("nguyenvana@gmail.com",  "Nguyễn Văn An",     "0912345678"),
            ("tranthib@gmail.com",    "Trần Thị Bình",     "0987654321"),
            ("levanc@gmail.com",      "Lê Văn Cường",      "0901234567"),
            ("phamthid@gmail.com",    "Phạm Thị Duyên",    "0976543210"),
            ("hoange@gmail.com",      "Hoàng Minh Đức",    "0965432109"),
            ("vuthimai@gmail.com",    "Vũ Thị Mai",        "0936666777"),
            ("doquanghuy@gmail.com",  "Đỗ Quang Huy",      "0945555888"),
            ("buithutrang@gmail.com", "Bùi Thu Trang",     "0923333999"),
            ("nguyenphuctien@gmail.com", "Nguyễn Phúc Tiến", "0918888111"),
        };

        var customerUsers = new List<ApplicationUser>();
        foreach (var (email, name, phone) in customerAccounts)
        {
            var user = await userManager.FindByEmailAsync(email);
            if (user == null)
            {
                user = new ApplicationUser
                {
                    UserName    = email,
                    Email       = email,
                    FullName    = name,
                    PhoneNumber = phone,
                    EmailConfirmed = true,
                    IsActive    = true,
                    CreatedAt   = DateTime.Now.AddDays(-new Random(email.GetHashCode()).Next(7, 60))
                };
                var result = await userManager.CreateAsync(user, "Customer@123");
                if (result.Succeeded)
                    await userManager.AddToRoleAsync(user, "Customer");
            }
            customerUsers.Add(user);
        }

        // ── Seed Genres ────────────────────────────────────────
        if (!context.Genres.Any())
        {
            context.Genres.AddRange(
                new Genre { Name = "Hành động",            Description = "Phim hành động, võ thuật, phiêu lưu" },
                new Genre { Name = "Hài hước",             Description = "Phim hài, kịch tính nhẹ nhàng" },
                new Genre { Name = "Kinh dị",              Description = "Phim kinh dị, rùng rợn, giật gân" },
                new Genre { Name = "Tình cảm",             Description = "Phim tình cảm, lãng mạn, gia đình" },
                new Genre { Name = "Hoạt hình",            Description = "Phim hoạt hình, anime" },
                new Genre { Name = "Khoa học viễn tưởng",   Description = "Phim sci-fi, không gian, công nghệ" },
                new Genre { Name = "Tâm lý",               Description = "Phim tâm lý, kịch tính, trinh thám" },
                new Genre { Name = "Phiêu lưu",            Description = "Phim phiêu lưu, mạo hiểm" },
                new Genre { Name = "Tài liệu",             Description = "Phim tài liệu, lịch sử" }
            );
            await context.SaveChangesAsync();
        }

        // ── Seed Movies (15+ phim phong phú) ──────────────────
        if (!context.Movies.Any())
        {
            var genres = context.Genres.ToList();
            var actionGenre = genres.FirstOrDefault(g => g.Name == "Hành động");
            var comedyGenre = genres.FirstOrDefault(g => g.Name == "Hài hước");
            var horrorGenre = genres.FirstOrDefault(g => g.Name == "Kinh dị");
            var romanceGenre = genres.FirstOrDefault(g => g.Name == "Tình cảm");
            var animGenre   = genres.FirstOrDefault(g => g.Name == "Hoạt hình");
            var scifiGenre  = genres.FirstOrDefault(g => g.Name == "Khoa học viễn tưởng");
            var dramaGenre  = genres.FirstOrDefault(g => g.Name == "Tâm lý");
            var adventureGenre = genres.FirstOrDefault(g => g.Name == "Phiêu lưu");

            context.Movies.AddRange(
                // ── ĐANG CHIẾU (NowShowing) ──────────────────
                new Movie
                {
                    Title = "Avengers: Endgame",
                    PosterUrl = "/uploads/posters/poster_1.jpg",
                    Description = "Các siêu anh hùng Avengers tập hợp lần cuối cùng để chiến đấu với Thanos, cứu lấy vũ trụ khỏi sự hủy diệt trong trận chiến hoành tráng nhất lịch sử.",
                    Director = "Anthony & Joe Russo",
                    Actors = "Robert Downey Jr., Chris Evans, Scarlett Johansson, Chris Hemsworth",
                    Duration = 181,
                    ReleaseDate = DateTime.Today.AddDays(-30),
                    Status = MovieStatus.NowShowing,
                    Rating = 8.4m,
                    AgeRating = "C13",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=TcMBFSGVi1c",
                    GenreId = actionGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Spider-Man: Across the Spider-Verse",
                    PosterUrl = "/uploads/posters/poster_2.jpg",
                    Description = "Miles Morales trở lại trong cuộc phiêu lưu xuyên đa vũ trụ, gặp gỡ hàng loạt phiên bản Spider-Man và đối mặt với mối đe dọa lớn nhất từ trước tới nay.",
                    Director = "Joaquim Dos Santos, Kemp Powers",
                    Actors = "Shameik Moore, Hailee Steinfeld, Oscar Isaac",
                    Duration = 140,
                    ReleaseDate = DateTime.Today.AddDays(-14),
                    Status = MovieStatus.NowShowing,
                    Rating = 8.7m,
                    AgeRating = "P",
                    Language = "Lồng tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=cqGjhVJWtEg",
                    GenreId = animGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Oppenheimer",
                    PosterUrl = "/uploads/posters/poster_3.jpg",
                    Description = "Câu chuyện về J. Robert Oppenheimer - cha đẻ của bom nguyên tử, từ quá trình phát triển đến những hậu quả đạo đức mà ông phải đối mặt.",
                    Director = "Christopher Nolan",
                    Actors = "Cillian Murphy, Robert Downey Jr., Emily Blunt, Matt Damon",
                    Duration = 180,
                    ReleaseDate = DateTime.Today.AddDays(-21),
                    Status = MovieStatus.NowShowing,
                    Rating = 8.3m,
                    AgeRating = "C16",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=uYPbbksJxIg",
                    GenreId = dramaGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Doraemon: Nobita và Bản Giao Hưởng Địa Cầu",
                    PosterUrl = "/uploads/posters/poster_4.jpg",
                    Description = "Nobita và nhóm bạn tham gia vào cuộc phiêu lưu âm nhạc kỳ diệu, nơi tiếng nhạc có sức mạnh cứu lấy cả thế giới.",
                    Director = "Kazuaki Imai",
                    Actors = "Megumi Ōhara, Yumi Kakazu, Subaru Kimura",
                    Duration = 100,
                    ReleaseDate = DateTime.Today.AddDays(-10),
                    Status = MovieStatus.NowShowing,
                    Rating = 7.5m,
                    AgeRating = "P",
                    Language = "Lồng tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=u2CRGWRQR_Q",
                    GenreId = animGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Mai",
                    PosterUrl = "/uploads/posters/poster_5.jpg",
                    Description = "Câu chuyện tình cảm đầy cảm xúc về Mai - cô gái mạnh mẽ với quá khứ đau buồn và hành trình tìm lại hạnh phúc giữa Sài Gòn nhộn nhịp.",
                    Director = "Trấn Thành",
                    Actors = "Phương Anh Đào, Tuấn Trần, Trấn Thành, Hồng Đào",
                    Duration = 131,
                    ReleaseDate = DateTime.Today.AddDays(-20),
                    Status = MovieStatus.NowShowing,
                    Rating = 7.8m,
                    AgeRating = "C13",
                    Language = "Tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=2GXHMS2DBzE",
                    GenreId = romanceGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Quật Mộ Trùng Ma",
                    PosterUrl = "/uploads/posters/poster_6.jpg",
                    Description = "Một nhóm bạn trẻ vô tình đánh thức thế lực tà ác cổ xưa khi khám phá ngôi mộ bí ẩn giữa rừng sâu.",
                    Director = "Trần Hữu Tấn",
                    Actors = "Quốc Trường, Jun Vũ, Lê Giang",
                    Duration = 108,
                    ReleaseDate = DateTime.Today.AddDays(-7),
                    Status = MovieStatus.NowShowing,
                    Rating = 6.9m,
                    AgeRating = "C18",
                    Language = "Tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=8kHSHsXQPoE",
                    GenreId = horrorGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Fast & Furious X",
                    PosterUrl = "/uploads/posters/poster_7.jpg",
                    Description = "Dom Toretto cùng gia đình đối đầu với kẻ thù nguy hiểm nhất - Dante, kẻ khao khát trả thù và sẵn sàng phá hủy mọi thứ.",
                    Director = "Louis Leterrier",
                    Actors = "Vin Diesel, Jason Momoa, John Cena, Michelle Rodriguez",
                    Duration = 141,
                    ReleaseDate = DateTime.Today.AddDays(-25),
                    Status = MovieStatus.NowShowing,
                    Rating = 7.2m,
                    AgeRating = "C13",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=32RAq6JzY-w",
                    GenreId = actionGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Cô Dâu Hào Môn",
                    PosterUrl = "/uploads/posters/poster_8.jpg",
                    Description = "Câu chuyện hài hước về cô gái bình dân vô tình bước vào thế giới thượng lưu đầy phức tạp và rắc rối.",
                    Director = "Vũ Ngọc Đãng",
                    Actors = "Lan Ngọc, Kaity Nguyễn, Kiều Minh Tuấn",
                    Duration = 115,
                    ReleaseDate = DateTime.Today.AddDays(-5),
                    Status = MovieStatus.NowShowing,
                    Rating = 7.0m,
                    AgeRating = "C13",
                    Language = "Tiếng Việt",
                    GenreId = comedyGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Dune: Part Two",
                    PosterUrl = "/uploads/posters/poster_9.jpg",
                    Description = "Paul Atreides hợp lực với người Fremen để trả thù những kẻ đã phá hủy gia đình mình, đồng thời cố gắng ngăn chặn tương lai kinh hoàng mà chỉ mình anh nhìn thấy.",
                    Director = "Denis Villeneuve",
                    Actors = "Timothée Chalamet, Zendaya, Austin Butler, Florence Pugh",
                    Duration = 166,
                    ReleaseDate = DateTime.Today.AddDays(-18),
                    Status = MovieStatus.NowShowing,
                    Rating = 8.5m,
                    AgeRating = "C13",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=Way9Dexny3w",
                    GenreId = scifiGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Kung Fu Panda 4",
                    PosterUrl = "/uploads/posters/poster_10.jpg",
                    Description = "Po nhận nhiệm vụ mới: tìm kiếm và huấn luyện Dragon Warrior kế nhiệm trước khi đối đầu với phù thủy tắc kè hoa Chameleon.",
                    Director = "Mike Mitchell",
                    Actors = "Jack Black, Awkwafina, Viola Davis",
                    Duration = 94,
                    ReleaseDate = DateTime.Today.AddDays(-12),
                    Status = MovieStatus.NowShowing,
                    Rating = 7.1m,
                    AgeRating = "P",
                    Language = "Lồng tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=_inKs4eeHiI",
                    GenreId = animGenre?.GenreId,
                    IsActive = true
                },

                // ── SẮP CHIẾU (ComingSoon) ───────────────────
                new Movie
                {
                    Title = "Deadpool & Wolverine",
                    PosterUrl = "/uploads/posters/poster_11.jpg",
                    Description = "Deadpool kéo Wolverine ra khỏi cuộc sống ẩn dật để cùng nhau thực hiện nhiệm vụ chống lại kẻ thù chung đe dọa cả đa vũ trụ.",
                    Director = "Shawn Levy",
                    Actors = "Ryan Reynolds, Hugh Jackman",
                    Duration = 127,
                    ReleaseDate = DateTime.Today.AddDays(7),
                    Status = MovieStatus.ComingSoon,
                    AgeRating = "C18",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=73_1biulkYk",
                    GenreId = actionGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Inside Out 2",
                    PosterUrl = "/uploads/posters/poster_12.jpg",
                    Description = "Riley bước vào tuổi teen với những cảm xúc mới: Lo Lắng, Ghen Tị, Chán Nản và Xấu Hổ gia nhập đội cảm xúc, gây ra nhiều rắc rối bất ngờ.",
                    Director = "Kelsey Mann",
                    Actors = "Amy Poehler, Maya Hawke, Ayo Edebiri",
                    Duration = 96,
                    ReleaseDate = DateTime.Today.AddDays(14),
                    Status = MovieStatus.ComingSoon,
                    AgeRating = "P",
                    Language = "Lồng tiếng Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=LEjhY15eCx0",
                    GenreId = animGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Lật Mặt 7: Một Điều Ước",
                    PosterUrl = "/uploads/posters/poster_13.jpg",
                    Description = "Phần tiếp theo của series Lật Mặt với câu chuyện gia đình đầy xúc động và những bước ngoặt bất ngờ.",
                    Director = "Lý Hải",
                    Actors = "Trấn Thành, Ốc Thanh Vân, Quách Ngọc Tuyên",
                    Duration = 135,
                    ReleaseDate = DateTime.Today.AddDays(10),
                    Status = MovieStatus.ComingSoon,
                    AgeRating = "C13",
                    Language = "Tiếng Việt",
                    GenreId = dramaGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Godzilla x Kong: Đế Chế Mới",
                    PosterUrl = "/uploads/posters/poster_14.jpg",
                    Description = "Godzilla và Kong phải hợp tác chống lại mối đe dọa từ sâu trong lòng đất - nơi ẩn chứa bí mật về nguồn gốc của các Titan.",
                    Director = "Adam Wingard",
                    Actors = "Rebecca Hall, Brian Tyree Henry, Dan Stevens",
                    Duration = 115,
                    ReleaseDate = DateTime.Today.AddDays(3),
                    Status = MovieStatus.ComingSoon,
                    AgeRating = "C13",
                    Language = "Phụ đề Việt",
                    TrailerUrl = "https://www.youtube.com/watch?v=lV1OOlGwExM",
                    GenreId = actionGenre?.GenreId,
                    IsActive = true
                },
                new Movie
                {
                    Title = "Twisters",
                    PosterUrl = "/uploads/posters/poster_15.jpg",
                    Description = "Một chuyên gia khí tượng trở lại vùng đất lốc xoáy Oklahoma để thử nghiệm hệ thống cảnh báo sớm mới trong mùa bão kinh hoàng.",
                    Director = "Lee Isaac Chung",
                    Actors = "Daisy Edgar-Jones, Glen Powell",
                    Duration = 117,
                    ReleaseDate = DateTime.Today.AddDays(21),
                    Status = MovieStatus.ComingSoon,
                    AgeRating = "C13",
                    Language = "Phụ đề Việt",
                    GenreId = adventureGenre?.GenreId,
                    IsActive = true
                }
            );
            await context.SaveChangesAsync();
        }

        // ── Ensure All Movies Have Valid Local Poster URLs ───────
        var allExistingMovies = await context.Movies.ToListAsync();
        bool anyMoviePosterFixed = false;
        foreach (var m in allExistingMovies)
        {
            if (string.IsNullOrWhiteSpace(m.PosterUrl) || !m.PosterUrl.StartsWith("/uploads/posters/"))
            {
                int pNum = m.MovieId;
                if (pNum < 1 || pNum > 15) pNum = ((m.MovieId - 1) % 15) + 1;
                m.PosterUrl = $"/uploads/posters/poster_{pNum}.jpg";
                anyMoviePosterFixed = true;
            }
        }
        foreach (var m in allExistingMovies)
        {
            bool isVn = m.Language != null && m.Language.Contains("Tiếng Việt", StringComparison.OrdinalIgnoreCase) && !m.Language.Contains("Phụ đề", StringComparison.OrdinalIgnoreCase) && !m.Language.Contains("Lồng tiếng", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(m.Country) || (m.Country == "Mỹ" && isVn))
            {
                m.Country = isVn ? "Việt Nam" : "Mỹ";
                anyMoviePosterFixed = true;
            }
            if (string.IsNullOrWhiteSpace(m.Format))
            {
                m.Format = m.Duration >= 140 ? "IMAX 2D" : "2D";
                anyMoviePosterFixed = true;
            }
            if (string.IsNullOrWhiteSpace(m.SubtitleType))
            {
                m.SubtitleType = isVn ? "Tiếng Việt gốc" : (m.Language ?? "Phụ đề Việt");
                anyMoviePosterFixed = true;
            }
        }
        if (anyMoviePosterFixed)
        {
            await context.SaveChangesAsync();
        }

        // ── 0. Seed Cinemas (Chuỗi cụm rạp thuộc hãng CineStar) ────
        if (!await context.Cinemas.AnyAsync())
        {
            context.Cinemas.AddRange(
                new Cinema
                {
                    Code = "CS-QT",
                    Name = "CineStar Quốc Thanh",
                    Address = "271 Nguyễn Trãi, Phường Nguyễn Cư Trinh, Quận 1, TP.HCM",
                    City = "TP. Hồ Chí Minh",
                    Hotline = "028 7300 8881",
                    Email = "quocthanh@cinestar.com.vn",
                    Description = "Cụm rạp trung tâm Quận 1 với hệ thống phòng chiếu chuẩn Dolby Surround 7.1 & IMAX Laser.",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                },
                new Cinema
                {
                    Code = "CS-HBT",
                    Name = "CineStar Hai Bà Trưng",
                    Address = "135 Hai Bà Trưng, Phường Bến Nghé, Quận 1, TP.HCM",
                    City = "TP. Hồ Chí Minh",
                    Hotline = "028 7300 8882",
                    Email = "haibatrung@cinestar.com.vn",
                    Description = "Tổ hợp rạp chiếu phim & giải trí hiện đại ngay trái tim Sài Gòn.",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                },
                new Cinema
                {
                    Code = "CS-BD",
                    Name = "CineStar Bình Dương (Sinh Viên)",
                    Address = "Nhà Văn Hóa Sinh Viên, ĐHQG TP.HCM, TP. Dĩ An, Bình Dương",
                    City = "Bình Dương",
                    Hotline = "028 7300 8883",
                    Email = "binhduong@cinestar.com.vn",
                    Description = "Cụm rạp hiện đại phục vụ khu đô thị Đại học Quốc gia TP.HCM.",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                }
            );
            await context.SaveChangesAsync();
        }

        var allCinemas = await context.Cinemas.OrderBy(c => c.CinemaId).ToListAsync();
        var defaultCinemaId = allCinemas.FirstOrDefault()?.CinemaId;

        // ── 1. Seed SeatTypes (seat_types) ─────────────────────
        if (!context.SeatTypes.Any())
        {
            context.SeatTypes.AddRange(
                new SeatType
                {
                    Code = "STANDARD",
                    Name = "Ghế Thường",
                    Surcharge = 0m,
                    ColSpan = 1,
                    ColorCode = "#6c757d",
                    Description = "Ghế tiêu chuẩn êm ái, góc nhìn tốt.",
                    IsActive = true
                },
                new SeatType
                {
                    Code = "VIP",
                    Name = "Ghế VIP",
                    Surcharge = 20000m,
                    ColSpan = 1,
                    ColorCode = "#ffc107",
                    Description = "Ghế VIP khu vực trung tâm góc nhìn hoàn hảo, bọc da cao cấp.",
                    IsActive = true
                },
                new SeatType
                {
                    Code = "COUPLE",
                    Name = "Ghế Đôi",
                    Surcharge = 50000m,
                    ColSpan = 2,
                    ColorCode = "#e83e8c",
                    Description = "Ghế đôi Sweetbox riêng tư lãng mạn dành cho cặp đôi (chiếm 2 cột lưới).",
                    IsActive = true
                }
            );
            await context.SaveChangesAsync();
        }

        var seatTypeMap = await context.SeatTypes.ToDictionaryAsync(st => st.Code, st => st);
        var standardType = seatTypeMap["STANDARD"];
        var vipType = seatTypeMap["VIP"];
        var coupleType = seatTypeMap["COUPLE"];

        // ── 2. Seed Screening Rooms & Seats (Có Hành lang & Ghế đôi) ──
        if (!context.ScreeningRooms.Any())
        {
            var rooms = new List<ScreeningRoom>
            {
                new ScreeningRoom
                {
                    RoomName = "Phòng 1 - Standard",
                    RoomType = RoomType.Standard,
                    TotalRows = 10,
                    TotalCols = 16,
                    Description = "Phòng chiếu tiêu chuẩn kỹ thuật số 2D âm thanh Dolby Surround 7.1",
                    IsActive = true
                },
                new ScreeningRoom
                {
                    RoomName = "Phòng 2 - VIP Gold",
                    RoomType = RoomType.VIP,
                    TotalRows = 10,
                    TotalCols = 16,
                    Description = "Phòng chiếu VIP cao cấp ghế ngả điện bọc da nhập khẩu",
                    IsActive = true
                },
                new ScreeningRoom
                {
                    RoomName = "Phòng 3 - IMAX Laser",
                    RoomType = RoomType.IMAX,
                    TotalRows = 10,
                    TotalCols = 16,
                    Description = "Màn chiếu IMAX Laser khổng lồ âm thanh Dolby Atmos đa tầng",
                    IsActive = true
                }
            };
            context.ScreeningRooms.AddRange(rooms);
            await context.SaveChangesAsync();

            // Sinh ma trận ghế thực tế có hành lang:
            // Ma trận 10 hàng x 16 cột
            // - Hàng ngang GridRow = 4 là hành lang ngăn cách Standard (hàng 1..3) và VIP (hàng 5..9)
            // - Cột dọc GridCol = 4 và GridCol = 13 là 2 lối đi bộ dọc phòng
            // - Hàng cuối GridRow = 10 là ghế Couple (ColSpan = 2), đặt tại các GridCol = 1, 5, 7, 9, 11, 14
            var allNewSeats = new List<Seat>();
            var rowLetters = new Dictionary<int, string>
            {
                { 1, "A" }, { 2, "B" }, { 3, "C" },
                // 4 là hành lang
                { 5, "D" }, { 6, "E" }, { 7, "F" }, { 8, "G" }, { 9, "H" },
                { 10, "J" }
            };

            foreach (var room in rooms)
            {
                for (int r = 1; r <= room.TotalRows; r++)
                {
                    if (r == 4) continue; // Hành lang ngang, không tạo ghế

                    var rowLetter = rowLetters[r];

                    if (r == 10)
                    {
                        // Hàng ghế đôi: ColSpan = 2, cách nhau 2 đơn vị GridCol
                        var coupleCols = new[] { 1, 5, 7, 9, 11, 14 };
                        int coupleSeatNum = 1;

                        foreach (var col in coupleCols)
                        {
                            allNewSeats.Add(new Seat
                            {
                                RoomId = room.RoomId,
                                RowLabel = rowLetter,
                                SeatNumber = coupleSeatNum++,
                                GridRow = r,
                                GridCol = col,
                                SeatTypeId = coupleType.SeatTypeId,
                                SeatTypeLegacy = SeatTypeEnum.Couple,
                                IsActive = true
                            });
                        }
                    }
                    else
                    {
                        // Hàng ghế đơn (Standard hoặc VIP)
                        var currentType = r <= 3 ? standardType : vipType;
                        var currentTypeEnum = r <= 3 ? SeatTypeEnum.Standard : SeatTypeEnum.VIP;
                        int seatNum = 1;

                        for (int c = 1; c <= room.TotalCols; c++)
                        {
                            // 2 hành lang dọc tại cột 4 và cột 13
                            if (c == 4 || c == 13) continue;

                            allNewSeats.Add(new Seat
                            {
                                RoomId = room.RoomId,
                                RowLabel = rowLetter,
                                SeatNumber = seatNum++,
                                GridRow = r,
                                GridCol = c,
                                SeatTypeId = currentType.SeatTypeId,
                                SeatTypeLegacy = currentTypeEnum,
                                IsActive = true
                            });
                        }
                    }
                }
            }

            context.Seats.AddRange(allNewSeats);
            await context.SaveChangesAsync();
        }

        // Phân bổ các phòng chiếu vào các cụm rạp thuộc hãng nếu chưa gắn CinemaId
        var existingRooms = await context.ScreeningRooms.OrderBy(r => r.RoomId).ToListAsync();
        if (allCinemas.Count > 0 && existingRooms.Any(r => r.CinemaId == null))
        {
            for (int i = 0; i < existingRooms.Count; i++)
            {
                if (existingRooms[i].CinemaId == null)
                {
                    existingRooms[i].CinemaId = allCinemas[i % allCinemas.Count].CinemaId;
                }
            }
            await context.SaveChangesAsync();
        }

        // ── 3. Seed Showtimes (7 ngày, nhiều suất chiếu) ───────
        if (!context.Showtimes.Any())
        {
            var movies = context.Movies.Where(m => m.Status == MovieStatus.NowShowing && m.IsActive).ToList();
            var rooms = context.ScreeningRooms.ToList();

            if (rooms.Any() && movies.Any())
            {
                var showtimes = new List<Showtime>();
                var prices = new Dictionary<int, decimal>();
                foreach (var rm in rooms)
                {
                    if (rm.RoomName.Contains("Standard")) prices[rm.RoomId] = 90000m;
                    else if (rm.RoomName.Contains("VIP")) prices[rm.RoomId] = 130000m;
                    else prices[rm.RoomId] = 180000m;
                }

                // Generate showtimes for 7 days (yesterday through +5 days)
                for (int dayOffset = -1; dayOffset <= 5; dayOffset++)
                {
                    var date = DateTime.Today.AddDays(dayOffset);
                    int movieIndex = 0;

                    foreach (var room in rooms)
                    {
                        // 5 suất mỗi phòng mỗi ngày: 9h, 12h, 15h, 18h30, 21h
                        var timeSlots = new[] { 9.0, 12.0, 15.0, 18.5, 21.0 };
                        foreach (var hour in timeSlots)
                        {
                            var movie = movies[movieIndex % movies.Count];
                            movieIndex++;

                            showtimes.Add(new Showtime
                            {
                                MovieId = movie.MovieId,
                                RoomId = room.RoomId,
                                StartTime = date.AddHours(hour),
                                EndTime = date.AddHours(hour).AddMinutes(movie.Duration + 15),
                                TicketPrice = prices.GetValueOrDefault(room.RoomId, 90000m),
                                Format = room.RoomName.Contains("IMAX") ? "IMAX" : "2D",
                                SubtitleType = movie.Language ?? "Phụ đề",
                                Status = ShowtimeStatus.Available
                            });
                        }
                    }
                }

                context.Showtimes.AddRange(showtimes);
                await context.SaveChangesAsync();
            }
        }
        else
        {
            // Auto-reschedule: if ALL Available showtimes are in the past, shift them to start from today.
            var availableShowtimes = context.Showtimes
                .Where(s => s.Status == ShowtimeStatus.Available)
                .ToList();

            bool allPast = availableShowtimes.Any() && availableShowtimes.All(s => s.StartTime < DateTime.Now);
            if (allPast)
            {
                var oldest = availableShowtimes.Min(s => s.StartTime.Date);
                int daysDiff = (DateTime.Today - oldest).Days;
                foreach (var st in availableShowtimes)
                {
                    st.StartTime = st.StartTime.AddDays(daysDiff);
                    if (st.EndTime.HasValue)
                        st.EndTime = st.EndTime.Value.AddDays(daysDiff);
                }
                await context.SaveChangesAsync();
            }
        }

        // ── 4. Tự động sinh ShowtimeSeats cho các suất chiếu ──
        var allShowtimesList = await context.Showtimes.ToListAsync();
        var showtimesWithoutSeats = allShowtimesList
            .Where(st => !context.ShowtimeSeats.Any(ss => ss.ShowtimeId == st.ShowtimeId))
            .ToList();

        if (showtimesWithoutSeats.Any())
        {
            var seatsWithTypes = await context.Seats
                .Where(s => s.IsActive)
                .Include(s => s.SeatType)
                .ToListAsync();

            var seatsByRoom = seatsWithTypes.GroupBy(s => s.RoomId).ToDictionary(g => g.Key, g => g.ToList());
            var newShowtimeSeats = new List<ShowtimeSeat>();

            foreach (var st in showtimesWithoutSeats)
            {
                if (seatsByRoom.TryGetValue(st.RoomId, out var roomSeats))
                {
                    foreach (var seat in roomSeats)
                    {
                        decimal surcharge = seat.SeatType?.Surcharge ?? 
                            (seat.SeatTypeLegacy == SeatTypeEnum.VIP ? 20000m : seat.SeatTypeLegacy == SeatTypeEnum.Couple ? 50000m : 0m);

                        newShowtimeSeats.Add(new ShowtimeSeat
                        {
                            ShowtimeId = st.ShowtimeId,
                            SeatId = seat.SeatId,
                            SeatTypeId = seat.SeatTypeId,
                            Price = st.TicketPrice + surcharge,
                            Status = ShowtimeSeatStatus.Available,
                            Version = 1,
                            CreatedAt = DateTime.UtcNow
                        });
                    }
                }
            }

            if (newShowtimeSeats.Any())
            {
                context.ShowtimeSeats.AddRange(newShowtimeSeats);
                await context.SaveChangesAsync();
            }
        }

        // ── Seed F&B Items ─────────────────────────────────────
        if (!context.FoodItems.Any())
        {
            context.FoodItems.AddRange(
                new FoodItem { Name = "Bắp rang bơ nhỏ",           Category = FoodCategory.Popcorn, Price = 49000,  Description = "Bắp rang bơ size nhỏ thơm ngon", ImageUrl = "/uploads/fnb/fnb_1.jpg", IsAvailable = true },
                new FoodItem { Name = "Bắp rang bơ vừa",           Category = FoodCategory.Popcorn, Price = 65000,  Description = "Bắp rang bơ size vừa", ImageUrl = "/uploads/fnb/fnb_2.jpg", IsAvailable = true },
                new FoodItem { Name = "Bắp rang bơ lớn",           Category = FoodCategory.Popcorn, Price = 79000,  Description = "Bắp rang bơ size lớn", ImageUrl = "/uploads/fnb/fnb_3.jpg", IsAvailable = true },
                new FoodItem { Name = "Bắp rang caramel",          Category = FoodCategory.Popcorn, Price = 69000,  Description = "Bắp rang vị caramel ngọt ngào", ImageUrl = "/uploads/fnb/fnb_4.jpg", IsAvailable = true },
                new FoodItem { Name = "Coca-Cola 22oz",            Category = FoodCategory.Drink,   Price = 39000,  Description = "Nước ngọt Coca-Cola size 22oz", ImageUrl = "/uploads/fnb/fnb_5.jpg", IsAvailable = true },
                new FoodItem { Name = "Pepsi 22oz",                Category = FoodCategory.Drink,   Price = 39000,  Description = "Nước ngọt Pepsi size 22oz", ImageUrl = "/uploads/fnb/fnb_6.jpg", IsAvailable = true },
                new FoodItem { Name = "Nước lọc",                  Category = FoodCategory.Drink,   Price = 20000,  Description = "Nước lọc đóng chai 500ml", ImageUrl = "/uploads/fnb/fnb_7.jpg", IsAvailable = true },
                new FoodItem { Name = "Trà đào",                   Category = FoodCategory.Drink,   Price = 45000,  Description = "Trà đào cam sả mát lạnh", ImageUrl = "/uploads/fnb/fnb_8.jpg", IsAvailable = true },
                new FoodItem { Name = "Combo 1: Bắp nhỏ + Coca",  Category = FoodCategory.Combo,   Price = 79000,  Description = "1 bắp rang nhỏ + 1 Coca-Cola 22oz", ImageUrl = "/uploads/fnb/fnb_9.jpg", IsAvailable = true },
                new FoodItem { Name = "Combo 2: Bắp lớn + 2 Coca",Category = FoodCategory.Combo,   Price = 149000, Description = "1 bắp rang lớn + 2 Coca-Cola 22oz", ImageUrl = "/uploads/fnb/fnb_10.jpg", IsAvailable = true },
                new FoodItem { Name = "Combo Couple: 2 Bắp vừa + 2 nước", Category = FoodCategory.Combo, Price = 189000, Description = "2 bắp rang vừa + 2 nước tùy chọn", ImageUrl = "/uploads/fnb/fnb_11.jpg", IsAvailable = true },
                new FoodItem { Name = "Nachos phô mai",            Category = FoodCategory.Snack,   Price = 55000,  Description = "Nachos giòn với sốt phô mai béo ngậy", ImageUrl = "/uploads/fnb/fnb_12.jpg", IsAvailable = true },
                new FoodItem { Name = "Hotdog",                    Category = FoodCategory.Snack,   Price = 45000,  Description = "Xúc xích nướng kẹp bánh mì", ImageUrl = "/uploads/fnb/fnb_13.jpg", IsAvailable = true },
                new FoodItem { Name = "Gà rán (3 miếng)",          Category = FoodCategory.Snack,   Price = 75000,  Description = "Gà rán giòn kiểu Hàn Quốc", ImageUrl = "/uploads/fnb/fnb_14.jpg", IsAvailable = true }
            );
            await context.SaveChangesAsync();
        }

        // ── Ensure All FoodItems Have Valid Local Image URLs ──────
        var allExistingFoods = await context.FoodItems.ToListAsync();
        bool anyFoodImageFixed = false;
        foreach (var f in allExistingFoods)
        {
            if (string.IsNullOrWhiteSpace(f.ImageUrl) || !f.ImageUrl.StartsWith("/uploads/fnb/"))
            {
                int fNum = f.FoodItemId;
                if (fNum < 1 || fNum > 14) fNum = ((f.FoodItemId - 1) % 14) + 1;
                f.ImageUrl = $"/uploads/fnb/fnb_{fNum}.jpg";
                anyFoodImageFixed = true;
            }
        }
        if (anyFoodImageFixed)
        {
            await context.SaveChangesAsync();
        }

        // ── Seed Vouchers (Sprint 3) ────────────────────────────
        if (!context.Vouchers.Any())
        {
            context.Vouchers.AddRange(
                new Voucher
                {
                    Code = "CINEMA10",
                    Description = "Giảm 10% hóa đơn đặt vé",
                    DiscountPercent = 10,
                    MaxDiscountAmount = 50000,
                    ValidFrom = DateTime.Today.AddDays(-30),
                    ValidTo = DateTime.Today.AddDays(90),
                    IsActive = true
                },
                new Voucher
                {
                    Code = "NEWUSER20",
                    Description = "Ưu đãi khách hàng mới – Giảm 20%",
                    DiscountPercent = 20,
                    MaxDiscountAmount = 100000,
                    ValidFrom = DateTime.Today.AddDays(-30),
                    ValidTo = DateTime.Today.AddDays(60),
                    UsageLimit = 100,
                    IsActive = true
                },
                new Voucher
                {
                    Code = "VIP30",
                    Description = "Ưu đãi VIP – Giảm 30% (tối đa 150k)",
                    DiscountPercent = 30,
                    MaxDiscountAmount = 150000,
                    ValidFrom = DateTime.Today.AddDays(-15),
                    ValidTo = DateTime.Today.AddDays(60),
                    IsActive = true
                },
                new Voucher
                {
                    Code = "WEEKEND15",
                    Description = "Cuối tuần vui vẻ – Giảm 15%",
                    DiscountPercent = 15,
                    MaxDiscountAmount = 80000,
                    ValidFrom = DateTime.Today,
                    ValidTo = DateTime.Today.AddDays(90),
                    IsActive = true
                },
                new Voucher
                {
                    Code = "SUMMER50K",
                    Description = "Mùa hè sôi động – Giảm 50.000đ",
                    DiscountType = DiscountType.FixedAmount,
                    DiscountAmount = 50000,
                    MinOrderAmount = 200000,
                    ValidFrom = DateTime.Today,
                    ValidTo = DateTime.Today.AddDays(45),
                    IsActive = true
                }
            );
            await context.SaveChangesAsync();
        }

        // ── Seed Demo Booking History ───────────────────────────
        // Only seed if no bookings exist yet
        if (!context.Bookings.Any() && customerUsers.Count >= 3)
        {
            var staffUser = await userManager.FindByEmailAsync("staff@cinema.com");
            var pastShowtimes = context.Showtimes
                .Where(s => s.StartTime < DateTime.Now)
                .Include(s => s.Room)
                .OrderBy(s => s.StartTime)
                .Take(12)
                .ToList();

            if (!pastShowtimes.Any())
            {
                // Create a few past showtimes for demo
                var movie1 = context.Movies.FirstOrDefault(m => m.Status == MovieStatus.NowShowing);
                var roomStd = context.ScreeningRooms.FirstOrDefault(r => r.RoomName.Contains("Standard"));
                if (movie1 != null && roomStd != null)
                {
                    for (int d = 5; d >= 1; d--)
                    {
                        pastShowtimes.Add(new Showtime
                        {
                            MovieId = movie1.MovieId,
                            RoomId = roomStd.RoomId,
                            StartTime = DateTime.Today.AddDays(-d).AddHours(14),
                            TicketPrice = 90000,
                            Status = ShowtimeStatus.Available
                        });
                    }
                    context.Showtimes.AddRange(pastShowtimes.Where(s => s.ShowtimeId == 0));
                    await context.SaveChangesAsync();
                    // Reload
                    pastShowtimes = context.Showtimes
                        .Where(s => s.StartTime < DateTime.Now)
                        .OrderBy(s => s.StartTime)
                        .Take(12)
                        .ToList();
                }
            }

            var allSeats = context.Seats.ToList();
            var vouchers = context.Vouchers.ToList();
            var foodItems = context.FoodItems.ToList();
            int bookingCount = 0;

            foreach (var showtime in pastShowtimes.Take(8))
            {
                // Pick a customer
                var custUser = customerUsers[bookingCount % customerUsers.Count];
                if (custUser == null) continue;

                var roomSeats = allSeats.Where(s => s.RoomId == showtime.RoomId && s.IsActive).ToList();
                if (!roomSeats.Any()) continue;

                // Pick 2-4 random seats
                var rng = new Random(showtime.ShowtimeId + bookingCount);
                int seatCount = rng.Next(2, 5);
                var selectedSeats = roomSeats
                    .OrderBy(_ => rng.Next())
                    .Take(seatCount)
                    .ToList();

                decimal ticketAmount = selectedSeats.Count * showtime.TicketPrice;

                // Maybe add F&B
                decimal fnbAmount = 0;
                var selectedFoods = new List<(FoodItem item, int qty)>();
                if (rng.Next(100) < 70) // 70% chance
                {
                    var food = foodItems[rng.Next(foodItems.Count)];
                    int qty = rng.Next(1, 3);
                    fnbAmount = food.Price * qty;
                    selectedFoods.Add((food, qty));
                }

                decimal totalAmount = ticketAmount + fnbAmount;

                // Maybe apply voucher
                decimal discountAmount = 0;
                Voucher? usedVoucher = null;
                if (rng.Next(100) < 40 && vouchers.Any()) // 40% chance
                {
                    usedVoucher = vouchers[rng.Next(vouchers.Count)];
                    if (usedVoucher.DiscountType == DiscountType.Percent)
                    {
                        discountAmount = totalAmount * usedVoucher.DiscountPercent / 100m;
                        if (usedVoucher.MaxDiscountAmount.HasValue)
                            discountAmount = Math.Min(discountAmount, usedVoucher.MaxDiscountAmount.Value);
                    }
                    else
                    {
                        discountAmount = usedVoucher.DiscountAmount;
                    }
                }

                decimal finalAmount = Math.Max(0, totalAmount - discountAmount);

                var bookingCode = $"BK-{DateTime.Today:yyyyMMdd}-{bookingCount + 1:D4}";
                var bookingTime = showtime.StartTime.AddHours(-rng.Next(1, 48));

                var booking = new Booking
                {
                    UserId = custUser.Id,
                    ShowtimeId = showtime.ShowtimeId,
                    VoucherId = usedVoucher?.VoucherId,
                    BookingCode = bookingCode,
                    BookingTime = bookingTime,
                    TicketAmount = ticketAmount,
                    FnBAmount = fnbAmount,
                    TotalAmount = totalAmount,
                    DiscountAmount = discountAmount,
                    FinalAmount = finalAmount,
                    Status = BookingStatus.Confirmed,
                    PaymentStatus = PaymentStatus.Paid,
                    PaymentMethod = (PaymentMethod)(rng.Next(3)),
                    PaymentReference = $"PAY-{Guid.NewGuid().ToString()[..8].ToUpper()}",
                    PaidAt = bookingTime.AddMinutes(rng.Next(1, 10)),
                    ContactEmail = custUser.Email,
                    ContactPhone = custUser.PhoneNumber,
                    TicketEmailSent = true,
                    TicketEmailSentAt = bookingTime.AddMinutes(rng.Next(10, 30)),
                    CreatedAt = bookingTime
                };

                context.Bookings.Add(booking);
                await context.SaveChangesAsync();

                // Cập nhật trạng thái ShowtimeSeats sang Reserved
                var bookedSeatIds = selectedSeats.Select(s => s.SeatId).ToHashSet();
                var stSeatsToReserve = await context.ShowtimeSeats
                    .Where(ss => ss.ShowtimeId == showtime.ShowtimeId && bookedSeatIds.Contains(ss.SeatId))
                    .ToListAsync();
                foreach (var ss in stSeatsToReserve)
                {
                    ss.Status = ShowtimeSeatStatus.Reserved;
                    ss.Version++;
                }

                // Create tickets for each seat (liên kết khóa ngoại ShowtimeSeatId)
                int ticketIdx = 0;
                foreach (var seat in selectedSeats)
                {
                    var ticketCode = $"TCK-{bookingCode[3..]}-{ticketIdx + 1:D2}";
                    var qrPayload = $"cinema-ticket:{booking.BookingId}:{ticketCode}";
                    var matchedStSeat = stSeatsToReserve.FirstOrDefault(ss => ss.SeatId == seat.SeatId);

                    // Some tickets have been checked in (past showtimes)
                    bool isCheckedIn = showtime.StartTime < DateTime.Now.AddHours(-2) && rng.Next(100) < 80;

                    context.Tickets.Add(new Ticket
                    {
                        BookingId = booking.BookingId,
                        ShowtimeId = showtime.ShowtimeId,
                        SeatId = seat.SeatId,
                        ShowtimeSeatId = matchedStSeat?.ShowtimeSeatId,
                        TicketCode = ticketCode,
                        SeatCode = $"{seat.RowLabel}{seat.SeatNumber}",
                        UnitPrice = showtime.TicketPrice,
                        Status = isCheckedIn ? TicketStatus.CheckedIn : TicketStatus.Issued,
                        QrPayload = qrPayload,
                        CheckedInAt = isCheckedIn ? showtime.StartTime.AddMinutes(rng.Next(-15, 5)) : null,
                        CheckedInByUserId = isCheckedIn ? staffUser?.Id : null,
                        CreatedAt = bookingTime
                    });
                    ticketIdx++;
                }

                // 10 Bảng chuẩn: Thêm Payment
                context.Payments.Add(new Payment
                {
                    BookingId = booking.BookingId,
                    Amount = booking.FinalAmount,
                    Method = booking.PaymentMethod ?? PaymentMethod.Cash,
                    Provider = PaymentProvider.VietQR,
                    TransactionCode = booking.PaymentReference,
                    Status = PaymentStatus.Paid,
                    PaidAt = booking.PaidAt,
                    GatewayResponse = "{\"code\":\"00\",\"desc\":\"Thanh toan VietQR Napas 247 thanh cong\"}",
                    CreatedAt = booking.BookingTime
                });

                // 10 Bảng chuẩn: Thêm BookingConcessions
                foreach (var (food, qty) in selectedFoods)
                {
                    context.BookingConcessions.Add(new BookingConcession
                    {
                        BookingId = booking.BookingId,
                        FoodItemId = food.FoodItemId,
                        Quantity = qty,
                        UnitPrice = food.Price,
                        ItemName = food.Name,
                        CreatedAt = bookingTime
                    });
                }
                await context.SaveChangesAsync();
                bookingCount++;
            }
        }

        // ── Seed Rich Demo Reviews for All Movies (SCRUM-28) ────
        if (context.Reviews.Count() < 25 && customerUsers.Any())
        {
            var userDict = customerUsers.Where(u => !string.IsNullOrEmpty(u.Email))
                                        .ToDictionary(u => u.Email!.ToLowerInvariant(), u => u);

            var allMoviesForReviews = await context.Movies.ToListAsync();

            var richReviewSeeds = new (string MovieTitle, string UserEmail, int Rating, string Comment, ReviewStatus Status, int DaysAgo)[]
            {
                // 1. Avengers: Endgame
                ("Avengers: Endgame", "nguyenvana@gmail.com", 5, "Trận đại chiến cuối cùng quá mãn nhãn và xúc động! Khoảnh khắc Avengers Assemble và sự hy sinh của Iron Man khiến cả rạp vỡ òa nước mắt. Phim hay nhất của vũ trụ Marvel!", ReviewStatus.Published, 14),
                ("Avengers: Endgame", "tranthib@gmail.com", 5, "Đỉnh cao điện ảnh siêu anh hùng! Kỹ xảo CGI 10/10, âm thanh Dolby Atmos tại rạp nghe rung chuyển ghế. Rất xứng đáng với 3 tiếng ngồi rạp!", ReviewStatus.Published, 10),
                ("Avengers: Endgame", "levanc@gmail.com", 4, "Phim rất xúc động, mạch phim phần đầu hơi chậm nhưng nửa sau bùng nổ nghẹt thở. Cảm ơn Marvel vì một tuổi thơ tuyệt vời.", ReviewStatus.Published, 5),
                ("Avengers: Endgame", "phamthid@gmail.com", 5, "Xem lại lần thứ 2 tại rạp vẫn nổi da gà. Diễn xuất của Robert Downey Jr. và Chris Evans quá xuất sắc.", ReviewStatus.Published, 2),

                // 2. Spider-Man: Across the Spider-Verse
                ("Spider-Man: Across the Spider-Verse", "levanc@gmail.com", 5, "Đồ họa và phong cách hoạt hình vượt trên mọi chuẩn mực! Mỗi vũ trụ một phong cách vẽ riêng biệt cực kỳ sáng tạo. Nhạc phim và cốt truyện cuốn hút từ đầu đến cuối.", ReviewStatus.Published, 18),
                ("Spider-Man: Across the Spider-Verse", "tranthib@gmail.com", 5, "Một kiệt tác nghệ thuật thị giác! Diễn biến tâm lý của Miles Morales và Gwen Stacy chạm tới cảm xúc. Xem trên màn hình lớn thực sự choáng ngợp!", ReviewStatus.Published, 12),
                ("Spider-Man: Across the Spider-Verse", "vuthimai@gmail.com", 4, "Phim siêu cuốn, màu sắc sống động bùng nổ thị giác. Điểm trừ duy nhất là kết thúc mở để chờ phần tiếp theo làm háo hức quá.", ReviewStatus.Published, 6),

                // 3. Oppenheimer
                ("Oppenheimer", "hoange@gmail.com", 5, "Đúng chất bậc thầy Christopher Nolan! Âm thanh vụ nổ Trinity khiến cả rạp nín thở thót tim. Cillian Murphy diễn xuất bằng ánh mắt quá đỉnh cao, xứng đáng tượng vàng Oscar.", ReviewStatus.Published, 20),
                ("Oppenheimer", "doquanghuy@gmail.com", 5, "Phim lịch sử khoa học kịch tính như phim hành động. Âm nhạc của Ludwig Göransson dồn dập tạo cảm giác căng thẳng tột độ.", ReviewStatus.Published, 15),
                ("Oppenheimer", "nguyenvana@gmail.com", 4, "Hội thoại dày đặc đòi hỏi tập trung cao độ, nhưng từng chi tiết đều đắt giá. Một tác phẩm điện ảnh kinh điển thực thụ.", ReviewStatus.Published, 8),
                ("Oppenheimer", "buithutrang@gmail.com", 1, "Phim nhiều lời thoại và thuật ngữ khoa học quá, hơi khó theo dõi với người xem phổ thông...", ReviewStatus.Hidden, 7),

                // 4. Doraemon: Nobita và Bản Giao Hưởng Địa Cầu
                ("Doraemon: Nobita và Bản Giao Hưởng Địa Cầu", "tranthib@gmail.com", 5, "Phim hoạt hình dễ thương, âm nhạc giao hưởng du dương tuyệt vời! Cả người lớn lẫn trẻ em đều thích mê. Rất thích hợp đi xem cùng gia đình cuối tuần.", ReviewStatus.Published, 16),
                ("Doraemon: Nobita và Bản Giao Hưởng Địa Cầu", "buithutrang@gmail.com", 4, "Đưa bé nhà mình đi xem mà mẹ cũng khóc theo. Tình bạn của nhóm bạn Nobita và thông điệp âm nhạc kết nối trái đất rất ý nghĩa.", ReviewStatus.Published, 9),
                ("Doraemon: Nobita và Bản Giao Hưởng Địa Cầu", "levanc@gmail.com", 5, "Hình ảnh vẽ cực đẹp, âm thanh rạp chiếu sống động. Mỗi mùa hè được xem một phần Doraemon là niềm vui trọn vẹn của tuổi thơ.", ReviewStatus.Published, 3),

                // 5. Mai
                ("Mai", "phamthid@gmail.com", 5, "Phim xúc động sâu sắc, phản ánh chân thực số phận người phụ nữ và áp lực gia đình. Phương Anh Đào và Tuấn Trần diễn xuất quá ăn ý, khóc ướt cả khăn giấy.", ReviewStatus.Published, 22),
                ("Mai", "nguyenphuctien@gmail.com", 4, "Góc quay và màu phim rất đẹp, chất lượng âm thanh tốt. Kịch bản lắng đọng, câu thoại thấm thía để lại nhiều suy ngẫm sau khi bước ra khỏi rạp.", ReviewStatus.Published, 13),
                ("Mai", "tranthib@gmail.com", 4, "Trấn Thành đã làm một bộ phim rất chỉn chu và cảm xúc. Rạp CineStar phục vụ bắp nước ngon, ghế ngồi êm ái.", ReviewStatus.Published, 4),

                // 6. Quật Mộ Trùng Ma
                ("Quật Mộ Trùng Ma", "doquanghuy@gmail.com", 5, "Phim kinh dị tâm linh Hàn Quốc quá xuất sắc! Yếu tố phong thủy, trừ tà và lịch sử đan xen nghẹt thở. Kim Go Eun và Lee Do Hyun diễn đỉnh chóp!", ReviewStatus.Published, 25),
                ("Quật Mộ Trùng Ma", "vuthimai@gmail.com", 5, "Không khí u ám, rùng rợn bao trùm từ đầu đến cuối. Âm thanh rạp hiệu ứng vòm chân thực làm giật thót tim mấy phen. Đáng tiền vé!", ReviewStatus.Published, 17),
                ("Quật Mộ Trùng Ma", "nguyenvana@gmail.com", 4, "Nửa đầu phim không khí cực kỳ cuốn hút và ma mị, nửa sau hơi hướng hành động nhưng vẫn rất hồi hộp và thỏa mãn.", ReviewStatus.Published, 11),

                // 7. Fast & Furious X
                ("Fast & Furious X", "nguyenphuctien@gmail.com", 4, "Phim hành động thuần giải trí đỉnh cao! Những pha đua xe cháy nổ bất chấp vật lý xem cực kỳ đã mắt. Jason Momoa đóng phản diện quái chiêu rất cuốn hút.", ReviewStatus.Published, 19),
                ("Fast & Furious X", "levanc@gmail.com", 4, "Xem rạp âm thanh gầm rú của động cơ xe phê chữ ê kéo dài. Đi cùng hội bạn xem giải trí cuối tuần xả stress cực chuẩn.", ReviewStatus.Published, 14),
                ("Fast & Furious X", "hoange@gmail.com", 3, "Kịch bản hơi phi lý nhưng xem kỹ xảo hành động thì vẫn rất sướng và mãn nhãn.", ReviewStatus.Published, 6),

                // 8. Cô Dâu Hào Môn
                ("Cô Dâu Hào Môn", "buithutrang@gmail.com", 4, "Kịch bản trào phúng thú vị về gia đình giả giàu để đổi đời. Diễn xuất của Uyển Ân và Thu Trang rất duyên dáng, mang lại nhiều tiếng cười sảng khoái.", ReviewStatus.Published, 12),
                ("Cô Dâu Hào Môn", "phamthid@gmail.com", 4, "Phục trang và bối cảnh xa hoa lộng lẫy. Phim nhẹ nhàng, hài hước, xem vừa giải trí vừa thấy được giá trị của tình cảm gia đình.", ReviewStatus.Published, 5),

                // 9. Dune: Part Two
                ("Dune: Part Two", "hoange@gmail.com", 5, "Tuyệt phẩm khoa học viễn tưởng vĩ đại của thập kỷ! Sa mạc Arrakis hiện lên kỳ vĩ, đàn sâu cát khổng lồ choáng ngợp. Bắt buộc phải xem trên màn hình lớn!", ReviewStatus.Published, 24),
                ("Dune: Part Two", "nguyenvana@gmail.com", 5, "Âm thanh của Hans Zimmer gầm vang rung chuyển cả lồng ngực. Diễn xuất của Timothée Chalamet và Zendaya thăng hoa tột bậc.", ReviewStatus.Published, 16),
                ("Dune: Part Two", "doquanghuy@gmail.com", 5, "Xứng đáng từng xu tiền vé! Mãn nhãn về cả phần nhìn lẫn phần nghe, nhịp phim kịch tính không rời mắt được một giây.", ReviewStatus.Published, 8),

                // 10. Kung Fu Panda 4
                ("Kung Fu Panda 4", "tranthib@gmail.com", 5, "Gấu Po trở lại vẫn đáng yêu và tấu hài như ngày nào! Các màn võ thuật kết hợp hoạt hình mượt mà, rạp chiếu đông vui cười rôm rả.", ReviewStatus.Published, 15),
                ("Kung Fu Panda 4", "buithutrang@gmail.com", 4, "Phim ngắn gọn, vui nhộn, hình ảnh rực rỡ sắc màu. Các bạn nhỏ đi xem thích mê, combo bắp nước ngọt ngào rất ngon.", ReviewStatus.Published, 7),

                // 11. Deadpool & Wolverine
                ("Deadpool & Wolverine", "nguyenvana@gmail.com", 5, "Cặp đôi hoàn hảo Ryan Reynolds và Hugh Jackman! Hài bựa cực đỉnh, các màn cameo bất ngờ khiến cả rạp hò reo phấn khích. Phim Marvel đỉnh nhất năm!", ReviewStatus.Published, 18),
                ("Deadpool & Wolverine", "levanc@gmail.com", 5, "Đánh đấm bạo lực máu lửa đúng chuẩn 18+, nhạc phim thập niên 90-2000 chọn quá chất. Cười nghiêng ngả từ phút đầu đến tận cảnh after-credit.", ReviewStatus.Published, 10),
                ("Deadpool & Wolverine", "nguyenphuctien@gmail.com", 5, "Xem giải trí đã đời luôn! Fan cứng Marvel không thể bỏ qua bộ phim này.", ReviewStatus.Published, 4),
                ("Deadpool & Wolverine", "hoange@gmail.com", 5, "[SPOILER NỘI DUNG] Xuất hiện cả Blade và Gambit chiến đấu cùng nhau cực kỳ mãn nhãn!", ReviewStatus.Hidden, 3),

                // 12. Inside Out 2
                ("Inside Out 2", "phamthid@gmail.com", 5, "Pixar không bao giờ làm khán giả thất vọng! Nhân vật Lo Âu (Anxiety) được xây dựng quá chân thực, xem mà thấy đồng cảm sâu sắc. Rơi nước mắt vì thấy lại chính mình.", ReviewStatus.Published, 21),
                ("Inside Out 2", "vuthimai@gmail.com", 5, "Một bài học tâm lý trưởng thành vô cùng nhân văn cho cả người lớn. Phim sâu sắc, ấm áp và đong đầy tình yêu thương.", ReviewStatus.Published, 14),
                ("Inside Out 2", "buithutrang@gmail.com", 4, "Màu sắc tươi sáng, các nhân vật cảm xúc mới cực kỳ đáng yêu. Rất khuyên mọi người nên đi xem để ôm lấy những cảm xúc bên trong mình.", ReviewStatus.Published, 5),

                // 13. Lật Mặt 7: Một Điều Ước
                ("Lật Mặt 7: Một Điều Ước", "nguyenvana@gmail.com", 5, "Phim của anh Lý Hải lần này chạm đến tận cùng cảm xúc tình mẫu tử. Câu chuyện bà Hai và những người con khiến cả rạp nghẹn ngào, khóc nức nở.", ReviewStatus.Published, 26),
                ("Lật Mặt 7: Một Điều Ước", "tranthib@gmail.com", 5, "Diễn xuất của má Thanh Hiền quá chân thật, mộc mạc và lay động lòng người. Phim gia đình Việt Nam hay nhất năm nay!", ReviewStatus.Published, 19),
                ("Lật Mặt 7: Một Điều Ước", "doquanghuy@gmail.com", 5, "Xem xong chỉ muốn gọi điện ngay về cho mẹ. Thông điệp hiếu thảo thiêng liêng và ý nghĩa vô cùng.", ReviewStatus.Published, 9),

                // 14. Godzilla x Kong: Đế Chế Mới
                ("Godzilla x Kong: Đế Chế Mới", "levanc@gmail.com", 5, "Quái thú choảng nhau từ lòng đất lên mặt đất rung chuyển cả rạp! Kỹ xảo CGI quá khủng, Kong đeo găng tay điện tử đấm cực kỳ uy lực.", ReviewStatus.Published, 17),
                ("Godzilla x Kong: Đế Chế Mới", "hoange@gmail.com", 4, "Hành động liên tục không ngơi nghỉ, kỹ xảo hoành tráng xem cực kỳ giải trí và đã mắt. Âm thanh rạp đập rung sàn.", ReviewStatus.Published, 8),

                // 15. Twisters
                ("Twisters", "doquanghuy@gmail.com", 4, "Kỹ xảo tái hiện bão xoáy kinh hoàng chân thực đến rợn người! Âm thanh rít gầm của gió lốc làm thót tim. Trải nghiệm xem rạp cực kỳ hồi hộp.", ReviewStatus.Published, 13),
                ("Twisters", "nguyenphuctien@gmail.com", 4, "Phim kịch tính nghẹt thở, diễn viên trẻ đẹp diễn xuất tự nhiên. Một bộ phim thảm họa thiên nhiên rất đáng xem ngoài rạp.", ReviewStatus.Published, 6)
            };

            foreach (var item in richReviewSeeds)
            {
                var movie = allMoviesForReviews.FirstOrDefault(m => m.Title.Equals(item.MovieTitle, StringComparison.OrdinalIgnoreCase));
                if (movie == null) continue;

                if (!userDict.TryGetValue(item.UserEmail.ToLowerInvariant(), out var user))
                    continue;

                bool exists = await context.Reviews.AnyAsync(r => r.UserId == user.Id && r.MovieId == movie.MovieId);
                if (exists) continue;

                context.Reviews.Add(new Review
                {
                    MovieId = movie.MovieId,
                    UserId = user.Id,
                    Rating = item.Rating,
                    Comment = item.Comment,
                    Status = item.Status,
                    CreatedAt = DateTime.Now.AddDays(-item.DaysAgo)
                });
            }
            await context.SaveChangesAsync();

            // Update movie average ratings based on published reviews
            var moviesToRate = await context.Movies.Include(m => m.Reviews).ToListAsync();
            foreach (var movie in moviesToRate)
            {
                var pubReviews = movie.Reviews.Where(r => r.Status == ReviewStatus.Published).ToList();
                if (pubReviews.Any())
                {
                    movie.Rating = Math.Round((decimal)pubReviews.Average(r => r.Rating), 1);
                }
            }
            await context.SaveChangesAsync();
        }
        // ── 8. Tự động sinh Suất chiếu Demo liên tục từ hôm nay và các đơn mẫu Test Quầy ──
        await EnsureUpcomingDemoShowtimesAndTestBookingsAsync(context);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>
    /// Xây dựng danh sách suất chiếu sắp tới cho toàn bộ phim đang chiếu (NowShowing)
    /// sao cho mỗi phim có ít nhất <paramref name="minUpcomingPerMovie"/> suất chiếu,
    /// phân bổ đều qua các ngày và không trùng khung giờ trong cùng phòng.
    /// </summary>
    public static List<Showtime> BuildUpcomingShowtimesForNowShowingMovies(
        IReadOnlyList<Movie> nowShowingMovies,
        IReadOnlyList<ScreeningRoom> rooms,
        IReadOnlyList<Showtime> existingShowtimes,
        DateTime now,
        int daysAhead = 7,
        int minUpcomingPerMovie = 8)
    {
        var activeMovies = nowShowingMovies
            .Where(m => m.IsActive && m.Status == MovieStatus.NowShowing)
            .OrderBy(m => m.MovieId)
            .ToList();

        var activeRooms = rooms
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomId)
            .ToList();

        if (!activeMovies.Any() || !activeRooms.Any() || daysAhead <= 0 || minUpcomingPerMovie <= 0)
            return new List<Showtime>();

        var prices = new Dictionary<int, decimal>(activeRooms.Count);
        foreach (var rm in activeRooms)
        {
            if (rm.RoomType == RoomType.IMAX || rm.RoomName.Contains("IMAX", StringComparison.OrdinalIgnoreCase))
                prices[rm.RoomId] = 180000m;
            else if (rm.RoomType == RoomType.VIP || rm.RoomName.Contains("VIP", StringComparison.OrdinalIgnoreCase))
                prices[rm.RoomId] = 130000m;
            else if (rm.RoomType == RoomType.Standard || rm.RoomName.Contains("Standard", StringComparison.OrdinalIgnoreCase))
                prices[rm.RoomId] = 90000m;
            else
                prices[rm.RoomId] = 100000m;
        }

        var occupiedByRoom = new Dictionary<int, List<(DateTime Start, DateTime End)>>();
        var totalUpcoming = activeMovies.ToDictionary(m => m.MovieId, _ => 0);
        var dayCount = new Dictionary<(int MovieId, DateTime Date), int>();

        foreach (var s in existingShowtimes)
        {
            if (s.Status == ShowtimeStatus.Canceled) continue;

            var existingEnd = s.EndTime ?? s.StartTime.AddMinutes(135);
            if (!occupiedByRoom.TryGetValue(s.RoomId, out var list))
            {
                list = new List<(DateTime Start, DateTime End)>();
                occupiedByRoom[s.RoomId] = list;
            }
            list.Add((s.StartTime, existingEnd));

            if (s.StartTime >= now && s.Status == ShowtimeStatus.Available && totalUpcoming.ContainsKey(s.MovieId))
            {
                totalUpcoming[s.MovieId]++;
                var key = (s.MovieId, s.StartTime.Date);
                dayCount[key] = dayCount.GetValueOrDefault(key) + 1;
            }
        }

        if (activeMovies.All(m => totalUpcoming[m.MovieId] >= minUpcomingPerMovie))
            return new List<Showtime>();

        var newShowtimes = new List<Showtime>();
        var baseDate = now.Date;

        for (int dayOffset = 0; dayOffset < daysAhead; dayOffset++)
        {
            var curDate = baseDate.AddDays(dayOffset);
            double[] timeSlots = dayOffset == 0
                ? new[] { 9.5, 11.5, 13.5, 15.75, 18.0, 20.25, 22.0 }
                : new[] { 9.0, 11.25, 13.5, 15.75, 18.0, 20.25, 22.0 };

            foreach (var hour in timeSlots)
            {
                foreach (var room in activeRooms)
                {
                    var startTime = curDate.AddHours(hour);
                    if (startTime < now.AddMinutes(15)) continue;

                    var candidate = activeMovies
                        .Where(m => totalUpcoming[m.MovieId] < minUpcomingPerMovie)
                        .OrderBy(m => dayCount.GetValueOrDefault((m.MovieId, curDate)))
                        .ThenBy(m => totalUpcoming[m.MovieId])
                        .ThenBy(m => m.MovieId)
                        .FirstOrDefault();

                    if (candidate == null)
                        return newShowtimes;

                    var endTime = startTime.AddMinutes(Math.Max(candidate.Duration, 60) + 15);

                    if (occupiedByRoom.TryGetValue(room.RoomId, out var intervals) &&
                        intervals.Any(iv => iv.Start < endTime && iv.End > startTime))
                    {
                        continue;
                    }

                    bool isImaxRoom = room.RoomType == RoomType.IMAX ||
                                      room.RoomName.Contains("IMAX", StringComparison.OrdinalIgnoreCase);
                    string rawFormat = isImaxRoom
                        ? "IMAX"
                        : (string.IsNullOrWhiteSpace(candidate.Format) ? "2D" : candidate.Format);
                    string rawSubtitle = string.IsNullOrWhiteSpace(candidate.SubtitleType)
                        ? (string.IsNullOrWhiteSpace(candidate.Language) ? "Phụ đề Việt" : candidate.Language)
                        : candidate.SubtitleType;
                    string rawNotes = $"Suất chiếu {candidate.Title} tại {room.Cinema?.Name ?? room.RoomName}";

                    newShowtimes.Add(new Showtime
                    {
                        MovieId = candidate.MovieId,
                        RoomId = room.RoomId,
                        StartTime = startTime,
                        EndTime = endTime,
                        TicketPrice = prices.GetValueOrDefault(room.RoomId, 90000m),
                        Format = Truncate(rawFormat, 20),
                        SubtitleType = Truncate(rawSubtitle, 50),
                        Status = ShowtimeStatus.Available,
                        Notes = Truncate(rawNotes, 500)
                    });

                    if (!occupiedByRoom.TryGetValue(room.RoomId, out intervals))
                    {
                        intervals = new List<(DateTime Start, DateTime End)>();
                        occupiedByRoom[room.RoomId] = intervals;
                    }
                    intervals.Add((startTime, endTime));

                    totalUpcoming[candidate.MovieId]++;
                    var dayKey = (candidate.MovieId, curDate);
                    dayCount[dayKey] = dayCount.GetValueOrDefault(dayKey) + 1;
                }
            }
        }

        return newShowtimes;
    }

    /// <summary>
    /// Sinh đầy đủ ShowtimeSeats cho danh sách suất chiếu đã lưu (tránh trùng lặp).
    /// </summary>
    public static async Task EnsureShowtimeSeatsAsync(
        ApplicationDbContext context,
        IReadOnlyCollection<Showtime> showtimes)
    {
        if (showtimes == null || showtimes.Count == 0) return;

        var showtimeIds = showtimes
            .Where(s => s.ShowtimeId > 0)
            .Select(s => s.ShowtimeId)
            .Distinct()
            .ToList();
        if (!showtimeIds.Any()) return;

        var existingSeatShowtimeIds = await context.ShowtimeSeats
            .Where(ss => showtimeIds.Contains(ss.ShowtimeId))
            .Select(ss => ss.ShowtimeId)
            .Distinct()
            .ToListAsync();
        var existingSet = existingSeatShowtimeIds.ToHashSet();

        var targetShowtimes = showtimes
            .Where(s => s.ShowtimeId > 0 && !existingSet.Contains(s.ShowtimeId))
            .ToList();
        if (!targetShowtimes.Any()) return;

        var roomIds = targetShowtimes.Select(s => s.RoomId).Distinct().ToList();
        var activeSeats = await context.Seats
            .Where(s => s.IsActive && roomIds.Contains(s.RoomId))
            .Include(s => s.SeatType)
            .ToListAsync();
        var seatsByRoom = activeSeats.GroupBy(s => s.RoomId).ToDictionary(g => g.Key, g => g.ToList());

        var newSeatsList = new List<ShowtimeSeat>();
        foreach (var st in targetShowtimes)
        {
            if (seatsByRoom.TryGetValue(st.RoomId, out var rSeats))
            {
                foreach (var seat in rSeats)
                {
                    decimal surcharge = seat.SeatType?.Surcharge ??
                        (seat.SeatTypeLegacy == SeatTypeEnum.VIP ? 20000m :
                         seat.SeatTypeLegacy == SeatTypeEnum.Couple ? 50000m : 0m);

                    newSeatsList.Add(new ShowtimeSeat
                    {
                        ShowtimeId = st.ShowtimeId,
                        SeatId = seat.SeatId,
                        SeatTypeId = seat.SeatTypeId,
                        Price = st.TicketPrice + surcharge,
                        Status = ShowtimeSeatStatus.Available,
                        Version = 1,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }
        }

        if (newSeatsList.Any())
        {
            context.ShowtimeSeats.AddRange(newSeatsList);
            await context.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Đảm bảo tất cả các phim đang chiếu (NowShowing) đều có suất chiếu sắp tới kèm sơ đồ ghế.
    /// </summary>
    public static async Task<int> EnsureShowtimesForNowShowingMoviesAsync(
        ApplicationDbContext context,
        int daysAhead = 7,
        int minUpcomingPerMovie = 8)
    {
        var now = DateTime.Now;
        var today = now.Date;

        var nowShowingMovies = await context.Movies
            .Where(m => m.IsActive && m.Status == MovieStatus.NowShowing)
            .OrderBy(m => m.MovieId)
            .ToListAsync();

        var rooms = await context.ScreeningRooms
            .Include(r => r.Cinema)
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomId)
            .ToListAsync();

        if (!nowShowingMovies.Any() || !rooms.Any())
            return 0;

        var existingShowtimes = await context.Showtimes
            .Where(s => s.StartTime >= today && s.Status != ShowtimeStatus.Canceled)
            .ToListAsync();

        var newShowtimes = BuildUpcomingShowtimesForNowShowingMovies(
            nowShowingMovies,
            rooms,
            existingShowtimes,
            now,
            daysAhead,
            minUpcomingPerMovie);

        if (!newShowtimes.Any())
            return 0;

        context.Showtimes.AddRange(newShowtimes);
        await context.SaveChangesAsync();

        await EnsureShowtimeSeatsAsync(context, newShowtimes);
        return newShowtimes.Count;
    }

    /// <summary>
    /// Đảm bảo luôn có đầy đủ suất chiếu demo cho hôm nay và 6 ngày tới,
    /// đồng thời chuẩn bị sẵn các đơn hàng mẫu để kiểm thử Quầy POS / Quét QR / In vé nhiệt.
    /// </summary>
    public static async Task EnsureUpcomingDemoShowtimesAndTestBookingsAsync(ApplicationDbContext context)
    {
        var now = DateTime.Now;

        // 1. Đảm bảo tất cả phim đang chiếu (NowShowing) đều có đủ suất chiếu sắp tới
        await EnsureShowtimesForNowShowingMoviesAsync(context, daysAhead: 7, minUpcomingPerMovie: 8);

        // 2. Tạo sẵn 3 đơn hàng mẫu đặc biệt để test ngay trên Quầy POS (/Counter):
        var staffUser = await context.Users.FirstOrDefaultAsync(u => u.Email == "staff@cinema.com");
        var customerUser = await context.Users.FirstOrDefaultAsync(u => u.Email == "customer@cinema.com") ?? staffUser;
        var foodItems = await context.FoodItems.Where(f => f.IsAvailable).ToListAsync();

        var demoShowtime = await context.Showtimes
            .Include(s => s.Room)
            .Where(s => s.StartTime >= now && s.Status == ShowtimeStatus.Available)
            .OrderBy(s => s.StartTime)
            .FirstOrDefaultAsync();

        if (demoShowtime != null && customerUser != null)
        {
            var stSeats = await context.ShowtimeSeats
                .Include(ss => ss.Seat)
                .Where(ss => ss.ShowtimeId == demoShowtime.ShowtimeId && ss.Status == ShowtimeSeatStatus.Available)
                .OrderBy(ss => ss.SeatId)
                .Take(6)
                .ToListAsync();

            // Mẫu 1: BK-DEMO-ONLINE-01 (Đã thanh toán Online, Chưa in vé, có sẵn Combo Bắp nước)
            if (!await context.Bookings.AnyAsync(b => b.BookingCode == "BK-DEMO-ONLINE-01") && stSeats.Count >= 2)
            {
                var seat1 = stSeats[0];
                var seat2 = stSeats[1];
                seat1.Status = ShowtimeSeatStatus.Reserved;
                seat2.Status = ShowtimeSeatStatus.Reserved;

                var bkg1 = new Booking
                {
                    BookingCode = "BK-DEMO-ONLINE-01",
                    UserId = customerUser.Id,
                    ShowtimeId = demoShowtime.ShowtimeId,
                    BookingTime = DateTime.Now.AddMinutes(-20),
                    TicketAmount = seat1.Price + seat2.Price,
                    FnBAmount = 109000,
                    TotalAmount = seat1.Price + seat2.Price + 109000,
                    FinalAmount = seat1.Price + seat2.Price + 109000,
                    Status = BookingStatus.Confirmed,
                    PaymentStatus = PaymentStatus.Paid,
                    PaymentMethod = PaymentMethod.BankCard,
                    PaymentReference = "VIETQR-DEMO-01",
                    PaidAt = DateTime.Now.AddMinutes(-18),
                    ContactEmail = customerUser.Email,
                    ContactPhone = "0901234567",
                    CreatedAt = DateTime.Now.AddMinutes(-20)
                };
                context.Bookings.Add(bkg1);
                await context.SaveChangesAsync();

                var tck1 = new Ticket
                {
                    BookingId = bkg1.BookingId,
                    ShowtimeId = demoShowtime.ShowtimeId,
                    SeatId = seat1.SeatId,
                    ShowtimeSeatId = seat1.ShowtimeSeatId,
                    TicketCode = "TCK-DEMO-01-A",
                    SeatCode = $"{seat1.Seat?.RowLabel}{seat1.Seat?.SeatNumber}",
                    UnitPrice = seat1.Price,
                    Status = TicketStatus.Issued,
                    QrPayload = $"cinema-ticket:{bkg1.BookingId}:TCK-DEMO-01-A",
                    IsPrinted = false,
                    CreatedAt = DateTime.Now.AddMinutes(-20)
                };
                var tck2 = new Ticket
                {
                    BookingId = bkg1.BookingId,
                    ShowtimeId = demoShowtime.ShowtimeId,
                    SeatId = seat2.SeatId,
                    ShowtimeSeatId = seat2.ShowtimeSeatId,
                    TicketCode = "TCK-DEMO-01-B",
                    SeatCode = $"{seat2.Seat?.RowLabel}{seat2.Seat?.SeatNumber}",
                    UnitPrice = seat2.Price,
                    Status = TicketStatus.Issued,
                    QrPayload = $"cinema-ticket:{bkg1.BookingId}:TCK-DEMO-01-B",
                    IsPrinted = false,
                    CreatedAt = DateTime.Now.AddMinutes(-20)
                };
                context.Tickets.AddRange(tck1, tck2);

                if (foodItems.Any())
                {
                    var fnb = foodItems.First();
                    context.BookingConcessions.Add(new BookingConcession
                    {
                        BookingId = bkg1.BookingId,
                        FoodItemId = fnb.FoodItemId,
                        Quantity = 1,
                        UnitPrice = fnb.Price,
                        ItemName = fnb.Name
                    });
                }
                await context.SaveChangesAsync();
            }

            // Mẫu 2: BK-DEMO-UPSELL-02 (Đã thanh toán Online, Chưa in vé, CHƯA có bắp nước -> Để Staff mời mua thêm bắp nước)
            if (!await context.Bookings.AnyAsync(b => b.BookingCode == "BK-DEMO-UPSELL-02") && stSeats.Count >= 4)
            {
                var seat3 = stSeats[2];
                var seat4 = stSeats[3];
                seat3.Status = ShowtimeSeatStatus.Reserved;
                seat4.Status = ShowtimeSeatStatus.Reserved;

                var bkg2 = new Booking
                {
                    BookingCode = "BK-DEMO-UPSELL-02",
                    UserId = customerUser.Id,
                    ShowtimeId = demoShowtime.ShowtimeId,
                    BookingTime = DateTime.Now.AddMinutes(-15),
                    TicketAmount = seat3.Price + seat4.Price,
                    FnBAmount = 0,
                    TotalAmount = seat3.Price + seat4.Price,
                    FinalAmount = seat3.Price + seat4.Price,
                    Status = BookingStatus.Confirmed,
                    PaymentStatus = PaymentStatus.Paid,
                    PaymentMethod = PaymentMethod.BankCard,
                    PaymentReference = "VIETQR-DEMO-02",
                    PaidAt = DateTime.Now.AddMinutes(-14),
                    ContactEmail = customerUser.Email,
                    ContactPhone = "0987654321",
                    CreatedAt = DateTime.Now.AddMinutes(-15)
                };
                context.Bookings.Add(bkg2);
                await context.SaveChangesAsync();

                context.Tickets.AddRange(
                    new Ticket
                    {
                        BookingId = bkg2.BookingId,
                        ShowtimeId = demoShowtime.ShowtimeId,
                        SeatId = seat3.SeatId,
                        ShowtimeSeatId = seat3.ShowtimeSeatId,
                        TicketCode = "TCK-DEMO-02-A",
                        SeatCode = $"{seat3.Seat?.RowLabel}{seat3.Seat?.SeatNumber}",
                        UnitPrice = seat3.Price,
                        Status = TicketStatus.Issued,
                        QrPayload = $"cinema-ticket:{bkg2.BookingId}:TCK-DEMO-02-A",
                        IsPrinted = false,
                        CreatedAt = DateTime.Now.AddMinutes(-15)
                    },
                    new Ticket
                    {
                        BookingId = bkg2.BookingId,
                        ShowtimeId = demoShowtime.ShowtimeId,
                        SeatId = seat4.SeatId,
                        ShowtimeSeatId = seat4.ShowtimeSeatId,
                        TicketCode = "TCK-DEMO-02-B",
                        SeatCode = $"{seat4.Seat?.RowLabel}{seat4.Seat?.SeatNumber}",
                        UnitPrice = seat4.Price,
                        Status = TicketStatus.Issued,
                        QrPayload = $"cinema-ticket:{bkg2.BookingId}:TCK-DEMO-02-B",
                        IsPrinted = false,
                        CreatedAt = DateTime.Now.AddMinutes(-15)
                    }
                );
                await context.SaveChangesAsync();
            }

            // Mẫu 3: BK-DEMO-PRINTED-03 (Vé ĐÃ IN VẬT LÝ trước đó -> Quét vào sẽ BẬT CHUÔNG BÁO ĐỎ TỪ CHỐI IN LẠI)
            if (!await context.Bookings.AnyAsync(b => b.BookingCode == "BK-DEMO-PRINTED-03") && stSeats.Count >= 6)
            {
                var seat5 = stSeats[4];
                var seat6 = stSeats[5];
                seat5.Status = ShowtimeSeatStatus.Reserved;
                seat6.Status = ShowtimeSeatStatus.Reserved;

                var bkg3 = new Booking
                {
                    BookingCode = "BK-DEMO-PRINTED-03",
                    UserId = customerUser.Id,
                    ShowtimeId = demoShowtime.ShowtimeId,
                    BookingTime = DateTime.Now.AddHours(-1),
                    TicketAmount = seat5.Price + seat6.Price,
                    FnBAmount = 85000,
                    TotalAmount = seat5.Price + seat6.Price + 85000,
                    FinalAmount = seat5.Price + seat6.Price + 85000,
                    Status = BookingStatus.Confirmed,
                    PaymentStatus = PaymentStatus.Paid,
                    PaymentMethod = PaymentMethod.Cash,
                    PaymentReference = "CASH-DEMO-03",
                    PaidAt = DateTime.Now.AddMinutes(-45),
                    ContactEmail = customerUser.Email,
                    ContactPhone = "0911223344",
                    CreatedAt = DateTime.Now.AddHours(-1)
                };
                context.Bookings.Add(bkg3);
                await context.SaveChangesAsync();

                context.Tickets.AddRange(
                    new Ticket
                    {
                        BookingId = bkg3.BookingId,
                        ShowtimeId = demoShowtime.ShowtimeId,
                        SeatId = seat5.SeatId,
                        ShowtimeSeatId = seat5.ShowtimeSeatId,
                        TicketCode = "TCK-DEMO-03-A",
                        SeatCode = $"{seat5.Seat?.RowLabel}{seat5.Seat?.SeatNumber}",
                        UnitPrice = seat5.Price,
                        Status = TicketStatus.CheckedIn,
                        QrPayload = $"cinema-ticket:{bkg3.BookingId}:TCK-DEMO-03-A",
                        IsPrinted = true,
                        PrintedAt = DateTime.Now.AddMinutes(-30),
                        PrintedByUserId = staffUser?.Id ?? customerUser.Id,
                        ThermalReceiptCode = "POS80-DEMO-PRINTED-99",
                        CreatedAt = DateTime.Now.AddHours(-1)
                    },
                    new Ticket
                    {
                        BookingId = bkg3.BookingId,
                        ShowtimeId = demoShowtime.ShowtimeId,
                        SeatId = seat6.SeatId,
                        ShowtimeSeatId = seat6.ShowtimeSeatId,
                        TicketCode = "TCK-DEMO-03-B",
                        SeatCode = $"{seat6.Seat?.RowLabel}{seat6.Seat?.SeatNumber}",
                        UnitPrice = seat6.Price,
                        Status = TicketStatus.CheckedIn,
                        QrPayload = $"cinema-ticket:{bkg3.BookingId}:TCK-DEMO-03-B",
                        IsPrinted = true,
                        PrintedAt = DateTime.Now.AddMinutes(-30),
                        PrintedByUserId = staffUser?.Id ?? customerUser.Id,
                        ThermalReceiptCode = "POS80-DEMO-PRINTED-99",
                        CreatedAt = DateTime.Now.AddHours(-1)
                    }
                );
                await context.SaveChangesAsync();
            }
        }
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
// [v1-draft-501] Legacy helper scheduled for cleanup
// [v1-draft-502] Legacy helper scheduled for cleanup
// [v1-draft-503] Legacy helper scheduled for cleanup
// [v1-draft-504] Legacy helper scheduled for cleanup
// [v1-draft-505] Legacy helper scheduled for cleanup
// [v1-draft-506] Legacy helper scheduled for cleanup
// [v1-draft-507] Legacy helper scheduled for cleanup
// [v1-draft-508] Legacy helper scheduled for cleanup
// [v1-draft-509] Legacy helper scheduled for cleanup
// [v1-draft-510] Legacy helper scheduled for cleanup
// [v1-draft-511] Legacy helper scheduled for cleanup
// [v1-draft-512] Legacy helper scheduled for cleanup
// [v1-draft-513] Legacy helper scheduled for cleanup
// [v1-draft-514] Legacy helper scheduled for cleanup
// [v1-draft-515] Legacy helper scheduled for cleanup
// [v1-draft-516] Legacy helper scheduled for cleanup
// [v1-draft-517] Legacy helper scheduled for cleanup
// [v1-draft-518] Legacy helper scheduled for cleanup
// [v1-draft-519] Legacy helper scheduled for cleanup
// [v1-draft-520] Legacy helper scheduled for cleanup
// [v1-draft-521] Legacy helper scheduled for cleanup
// [v1-draft-522] Legacy helper scheduled for cleanup
// [v1-draft-523] Legacy helper scheduled for cleanup
// [v1-draft-524] Legacy helper scheduled for cleanup
// [v1-draft-525] Legacy helper scheduled for cleanup
// [v1-draft-526] Legacy helper scheduled for cleanup
// [v1-draft-527] Legacy helper scheduled for cleanup
// [v1-draft-528] Legacy helper scheduled for cleanup
// [v1-draft-529] Legacy helper scheduled for cleanup
// [v1-draft-530] Legacy helper scheduled for cleanup
// [v1-draft-531] Legacy helper scheduled for cleanup
// [v1-draft-532] Legacy helper scheduled for cleanup
// [v1-draft-533] Legacy helper scheduled for cleanup
// [v1-draft-534] Legacy helper scheduled for cleanup
// [v1-draft-535] Legacy helper scheduled for cleanup
// [v1-draft-536] Legacy helper scheduled for cleanup
// [v1-draft-537] Legacy helper scheduled for cleanup
// [v1-draft-538] Legacy helper scheduled for cleanup
// [v1-draft-539] Legacy helper scheduled for cleanup
// [v1-draft-540] Legacy helper scheduled for cleanup
// [v1-draft-541] Legacy helper scheduled for cleanup
// [v1-draft-542] Legacy helper scheduled for cleanup
// [v1-draft-543] Legacy helper scheduled for cleanup
// [v1-draft-544] Legacy helper scheduled for cleanup
// [v1-draft-545] Legacy helper scheduled for cleanup
// [v1-draft-546] Legacy helper scheduled for cleanup
// [v1-draft-547] Legacy helper scheduled for cleanup
// [v1-draft-548] Legacy helper scheduled for cleanup
// [v1-draft-549] Legacy helper scheduled for cleanup
// [v1-draft-550] Legacy helper scheduled for cleanup
// [v1-draft-551] Legacy helper scheduled for cleanup
// [v1-draft-552] Legacy helper scheduled for cleanup
// [v1-draft-553] Legacy helper scheduled for cleanup
// [v1-draft-554] Legacy helper scheduled for cleanup
// [v1-draft-555] Legacy helper scheduled for cleanup
// [v1-draft-556] Legacy helper scheduled for cleanup
// [v1-draft-557] Legacy helper scheduled for cleanup
// [v1-draft-558] Legacy helper scheduled for cleanup
// [v1-draft-559] Legacy helper scheduled for cleanup
// [v1-draft-560] Legacy helper scheduled for cleanup
// [v1-draft-561] Legacy helper scheduled for cleanup
// [v1-draft-562] Legacy helper scheduled for cleanup
// [v1-draft-563] Legacy helper scheduled for cleanup
// [v1-draft-564] Legacy helper scheduled for cleanup
// [v1-draft-565] Legacy helper scheduled for cleanup
// [v1-draft-566] Legacy helper scheduled for cleanup
// [v1-draft-567] Legacy helper scheduled for cleanup
// [v1-draft-568] Legacy helper scheduled for cleanup
// [v1-draft-569] Legacy helper scheduled for cleanup
// [v1-draft-570] Legacy helper scheduled for cleanup
// [v1-draft-571] Legacy helper scheduled for cleanup
// [v1-draft-572] Legacy helper scheduled for cleanup
// [v1-draft-573] Legacy helper scheduled for cleanup
// [v1-draft-574] Legacy helper scheduled for cleanup
// [v1-draft-575] Legacy helper scheduled for cleanup
// [v1-draft-576] Legacy helper scheduled for cleanup
// [v1-draft-577] Legacy helper scheduled for cleanup
// [v1-draft-578] Legacy helper scheduled for cleanup
// [v1-draft-579] Legacy helper scheduled for cleanup
// [v1-draft-580] Legacy helper scheduled for cleanup
// [v1-draft-581] Legacy helper scheduled for cleanup
// [v1-draft-582] Legacy helper scheduled for cleanup
// [v1-draft-583] Legacy helper scheduled for cleanup
// [v1-draft-584] Legacy helper scheduled for cleanup
// [v1-draft-585] Legacy helper scheduled for cleanup
// [v1-draft-586] Legacy helper scheduled for cleanup
// [v1-draft-587] Legacy helper scheduled for cleanup
// [v1-draft-588] Legacy helper scheduled for cleanup
// [v1-draft-589] Legacy helper scheduled for cleanup
// [v1-draft-590] Legacy helper scheduled for cleanup
// [v1-draft-591] Legacy helper scheduled for cleanup
// [v1-draft-592] Legacy helper scheduled for cleanup
// [v1-draft-593] Legacy helper scheduled for cleanup
// [v1-draft-594] Legacy helper scheduled for cleanup
// [v1-draft-595] Legacy helper scheduled for cleanup
// [v1-draft-596] Legacy helper scheduled for cleanup
// [v1-draft-597] Legacy helper scheduled for cleanup
// [v1-draft-598] Legacy helper scheduled for cleanup
// [v1-draft-599] Legacy helper scheduled for cleanup
// [v1-draft-600] Legacy helper scheduled for cleanup
// [v1-draft-601] Legacy helper scheduled for cleanup
// [v1-draft-602] Legacy helper scheduled for cleanup
// [v1-draft-603] Legacy helper scheduled for cleanup
// [v1-draft-604] Legacy helper scheduled for cleanup
// [v1-draft-605] Legacy helper scheduled for cleanup
// [v1-draft-606] Legacy helper scheduled for cleanup
// [v1-draft-607] Legacy helper scheduled for cleanup
// [v1-draft-608] Legacy helper scheduled for cleanup
// [v1-draft-609] Legacy helper scheduled for cleanup
// [v1-draft-610] Legacy helper scheduled for cleanup
// [v1-draft-611] Legacy helper scheduled for cleanup
// [v1-draft-612] Legacy helper scheduled for cleanup
// [v1-draft-613] Legacy helper scheduled for cleanup
// [v1-draft-614] Legacy helper scheduled for cleanup
// [v1-draft-615] Legacy helper scheduled for cleanup
// [v1-draft-616] Legacy helper scheduled for cleanup
// [v1-draft-617] Legacy helper scheduled for cleanup
// [v1-draft-618] Legacy helper scheduled for cleanup
// [v1-draft-619] Legacy helper scheduled for cleanup
// [v1-draft-620] Legacy helper scheduled for cleanup
// [v1-draft-621] Legacy helper scheduled for cleanup
// [v1-draft-622] Legacy helper scheduled for cleanup
// [v1-draft-623] Legacy helper scheduled for cleanup
// [v1-draft-624] Legacy helper scheduled for cleanup
// [v1-draft-625] Legacy helper scheduled for cleanup
// [v1-draft-626] Legacy helper scheduled for cleanup
// [v1-draft-627] Legacy helper scheduled for cleanup
// [v1-draft-628] Legacy helper scheduled for cleanup
// [v1-draft-629] Legacy helper scheduled for cleanup
// [v1-draft-630] Legacy helper scheduled for cleanup
// [v1-draft-631] Legacy helper scheduled for cleanup
// [v1-draft-632] Legacy helper scheduled for cleanup
// [v1-draft-633] Legacy helper scheduled for cleanup
// [v1-draft-634] Legacy helper scheduled for cleanup
// [v1-draft-635] Legacy helper scheduled for cleanup
// [v1-draft-636] Legacy helper scheduled for cleanup
// [v1-draft-637] Legacy helper scheduled for cleanup
// [v1-draft-638] Legacy helper scheduled for cleanup
// [v1-draft-639] Legacy helper scheduled for cleanup
// [v1-draft-640] Legacy helper scheduled for cleanup
// [v1-draft-641] Legacy helper scheduled for cleanup
// [v1-draft-642] Legacy helper scheduled for cleanup
// [v1-draft-643] Legacy helper scheduled for cleanup
// [v1-draft-644] Legacy helper scheduled for cleanup
// [v1-draft-645] Legacy helper scheduled for cleanup
// [v1-draft-646] Legacy helper scheduled for cleanup
// [v1-draft-647] Legacy helper scheduled for cleanup
// [v1-draft-648] Legacy helper scheduled for cleanup
// [v1-draft-649] Legacy helper scheduled for cleanup
// [v1-draft-650] Legacy helper scheduled for cleanup
// [v1-draft-651] Legacy helper scheduled for cleanup
// [v1-draft-652] Legacy helper scheduled for cleanup
// [v1-draft-653] Legacy helper scheduled for cleanup
// [v1-draft-654] Legacy helper scheduled for cleanup
// [v1-draft-655] Legacy helper scheduled for cleanup
// [v1-draft-656] Legacy helper scheduled for cleanup
// [v1-draft-657] Legacy helper scheduled for cleanup
// [v1-draft-658] Legacy helper scheduled for cleanup
// [v1-draft-659] Legacy helper scheduled for cleanup
// [v1-draft-660] Legacy helper scheduled for cleanup
// [v1-draft-661] Legacy helper scheduled for cleanup
// [v1-draft-662] Legacy helper scheduled for cleanup
// [v1-draft-663] Legacy helper scheduled for cleanup
// [v1-draft-664] Legacy helper scheduled for cleanup
// [v1-draft-665] Legacy helper scheduled for cleanup
// [v1-draft-666] Legacy helper scheduled for cleanup
// [v1-draft-667] Legacy helper scheduled for cleanup
// [v1-draft-668] Legacy helper scheduled for cleanup
// [v1-draft-669] Legacy helper scheduled for cleanup
// [v1-draft-670] Legacy helper scheduled for cleanup
// [v1-draft-671] Legacy helper scheduled for cleanup
// [v1-draft-672] Legacy helper scheduled for cleanup
// [v1-draft-673] Legacy helper scheduled for cleanup
// [v1-draft-674] Legacy helper scheduled for cleanup
// [v1-draft-675] Legacy helper scheduled for cleanup
// [v1-draft-676] Legacy helper scheduled for cleanup
// [v1-draft-677] Legacy helper scheduled for cleanup
// [v1-draft-678] Legacy helper scheduled for cleanup
// [v1-draft-679] Legacy helper scheduled for cleanup
// [v1-draft-680] Legacy helper scheduled for cleanup
// [v1-draft-681] Legacy helper scheduled for cleanup
// [v1-draft-682] Legacy helper scheduled for cleanup
// [v1-draft-683] Legacy helper scheduled for cleanup
// [v1-draft-684] Legacy helper scheduled for cleanup
// [v1-draft-685] Legacy helper scheduled for cleanup
// [v1-draft-686] Legacy helper scheduled for cleanup
// [v1-draft-687] Legacy helper scheduled for cleanup
// [v1-draft-688] Legacy helper scheduled for cleanup
// [v1-draft-689] Legacy helper scheduled for cleanup
// [v1-draft-690] Legacy helper scheduled for cleanup
// [v1-draft-691] Legacy helper scheduled for cleanup
// [v1-draft-692] Legacy helper scheduled for cleanup
// [v1-draft-693] Legacy helper scheduled for cleanup
// [v1-draft-694] Legacy helper scheduled for cleanup
// [v1-draft-695] Legacy helper scheduled for cleanup
// [v1-draft-696] Legacy helper scheduled for cleanup
// [v1-draft-697] Legacy helper scheduled for cleanup
// [v1-draft-698] Legacy helper scheduled for cleanup
// [v1-draft-699] Legacy helper scheduled for cleanup
// [v1-draft-700] Legacy helper scheduled for cleanup
// [v1-draft-701] Legacy helper scheduled for cleanup
// [v1-draft-702] Legacy helper scheduled for cleanup
// [v1-draft-703] Legacy helper scheduled for cleanup
// [v1-draft-704] Legacy helper scheduled for cleanup
// [v1-draft-705] Legacy helper scheduled for cleanup
// [v1-draft-706] Legacy helper scheduled for cleanup
// [v1-draft-707] Legacy helper scheduled for cleanup
// [v1-draft-708] Legacy helper scheduled for cleanup
// [v1-draft-709] Legacy helper scheduled for cleanup
// [v1-draft-710] Legacy helper scheduled for cleanup
// [v1-draft-711] Legacy helper scheduled for cleanup
// [v1-draft-712] Legacy helper scheduled for cleanup
// [v1-draft-713] Legacy helper scheduled for cleanup
// [v1-draft-714] Legacy helper scheduled for cleanup
// [v1-draft-715] Legacy helper scheduled for cleanup
// [v1-draft-716] Legacy helper scheduled for cleanup
// [v1-draft-717] Legacy helper scheduled for cleanup
// [v1-draft-718] Legacy helper scheduled for cleanup
// [v1-draft-719] Legacy helper scheduled for cleanup
// [v1-draft-720] Legacy helper scheduled for cleanup
// [v1-draft-721] Legacy helper scheduled for cleanup
// [v1-draft-722] Legacy helper scheduled for cleanup
// [v1-draft-723] Legacy helper scheduled for cleanup
// [v1-draft-724] Legacy helper scheduled for cleanup
// [v1-draft-725] Legacy helper scheduled for cleanup
// [v1-draft-726] Legacy helper scheduled for cleanup
// [v1-draft-727] Legacy helper scheduled for cleanup
// [v1-draft-728] Legacy helper scheduled for cleanup
// [v1-draft-729] Legacy helper scheduled for cleanup
// [v1-draft-730] Legacy helper scheduled for cleanup
// [v1-draft-731] Legacy helper scheduled for cleanup
// [v1-draft-732] Legacy helper scheduled for cleanup
// [v1-draft-733] Legacy helper scheduled for cleanup
// [v1-draft-734] Legacy helper scheduled for cleanup
// [v1-draft-735] Legacy helper scheduled for cleanup
// [v1-draft-736] Legacy helper scheduled for cleanup
// [v1-draft-737] Legacy helper scheduled for cleanup
// [v1-draft-738] Legacy helper scheduled for cleanup
// [v1-draft-739] Legacy helper scheduled for cleanup
// [v1-draft-740] Legacy helper scheduled for cleanup
// [v1-draft-741] Legacy helper scheduled for cleanup
// [v1-draft-742] Legacy helper scheduled for cleanup
// [v1-draft-743] Legacy helper scheduled for cleanup
// [v1-draft-744] Legacy helper scheduled for cleanup
// [v1-draft-745] Legacy helper scheduled for cleanup
// [v1-draft-746] Legacy helper scheduled for cleanup
// [v1-draft-747] Legacy helper scheduled for cleanup
// [v1-draft-748] Legacy helper scheduled for cleanup
// [v1-draft-749] Legacy helper scheduled for cleanup
// [v1-draft-750] Legacy helper scheduled for cleanup
// [v1-draft-751] Legacy helper scheduled for cleanup
// [v1-draft-752] Legacy helper scheduled for cleanup
// [v1-draft-753] Legacy helper scheduled for cleanup
// [v1-draft-754] Legacy helper scheduled for cleanup
// [v1-draft-755] Legacy helper scheduled for cleanup
// [v1-draft-756] Legacy helper scheduled for cleanup
// [v1-draft-757] Legacy helper scheduled for cleanup
// [v1-draft-758] Legacy helper scheduled for cleanup
// [v1-draft-759] Legacy helper scheduled for cleanup
// [v1-draft-760] Legacy helper scheduled for cleanup
// [v1-draft-761] Legacy helper scheduled for cleanup
// [v1-draft-762] Legacy helper scheduled for cleanup
// [v1-draft-763] Legacy helper scheduled for cleanup
// [v1-draft-764] Legacy helper scheduled for cleanup
// [v1-draft-765] Legacy helper scheduled for cleanup
// [v1-draft-766] Legacy helper scheduled for cleanup
// [v1-draft-767] Legacy helper scheduled for cleanup
// [v1-draft-768] Legacy helper scheduled for cleanup
// [v1-draft-769] Legacy helper scheduled for cleanup
// [v1-draft-770] Legacy helper scheduled for cleanup
// [v1-draft-771] Legacy helper scheduled for cleanup
// [v1-draft-772] Legacy helper scheduled for cleanup
// [v1-draft-773] Legacy helper scheduled for cleanup
// [v1-draft-774] Legacy helper scheduled for cleanup
// [v1-draft-775] Legacy helper scheduled for cleanup
// [v1-draft-776] Legacy helper scheduled for cleanup
// [v1-draft-777] Legacy helper scheduled for cleanup
// [v1-draft-778] Legacy helper scheduled for cleanup
// [v1-draft-779] Legacy helper scheduled for cleanup
// [v1-draft-780] Legacy helper scheduled for cleanup
// [v1-draft-781] Legacy helper scheduled for cleanup
// [v1-draft-782] Legacy helper scheduled for cleanup
// [v1-draft-783] Legacy helper scheduled for cleanup
// [v1-draft-784] Legacy helper scheduled for cleanup
// [v1-draft-785] Legacy helper scheduled for cleanup
// [v1-draft-786] Legacy helper scheduled for cleanup
// [v1-draft-787] Legacy helper scheduled for cleanup
// [v1-draft-788] Legacy helper scheduled for cleanup
// [v1-draft-789] Legacy helper scheduled for cleanup
// [v1-draft-790] Legacy helper scheduled for cleanup
// [v1-draft-791] Legacy helper scheduled for cleanup
// [v1-draft-792] Legacy helper scheduled for cleanup
// [v1-draft-793] Legacy helper scheduled for cleanup
// [v1-draft-794] Legacy helper scheduled for cleanup
// [v1-draft-795] Legacy helper scheduled for cleanup
// [v1-draft-796] Legacy helper scheduled for cleanup
// [v1-draft-797] Legacy helper scheduled for cleanup
// [v1-draft-798] Legacy helper scheduled for cleanup
// [v1-draft-799] Legacy helper scheduled for cleanup
// [v1-draft-800] Legacy helper scheduled for cleanup
// [v1-draft-801] Legacy helper scheduled for cleanup
// [v1-draft-802] Legacy helper scheduled for cleanup
// [v1-draft-803] Legacy helper scheduled for cleanup
// [v1-draft-804] Legacy helper scheduled for cleanup
// [v1-draft-805] Legacy helper scheduled for cleanup
// [v1-draft-806] Legacy helper scheduled for cleanup
// [v1-draft-807] Legacy helper scheduled for cleanup
// [v1-draft-808] Legacy helper scheduled for cleanup
// [v1-draft-809] Legacy helper scheduled for cleanup
// [v1-draft-810] Legacy helper scheduled for cleanup
// [v1-draft-811] Legacy helper scheduled for cleanup
// [v1-draft-812] Legacy helper scheduled for cleanup
// [v1-draft-813] Legacy helper scheduled for cleanup
// [v1-draft-814] Legacy helper scheduled for cleanup
// [v1-draft-815] Legacy helper scheduled for cleanup
// [v1-draft-816] Legacy helper scheduled for cleanup
// [v1-draft-817] Legacy helper scheduled for cleanup
// [v1-draft-818] Legacy helper scheduled for cleanup
// [v1-draft-819] Legacy helper scheduled for cleanup
// [v1-draft-820] Legacy helper scheduled for cleanup
// [v1-draft-821] Legacy helper scheduled for cleanup
// [v1-draft-822] Legacy helper scheduled for cleanup
// [v1-draft-823] Legacy helper scheduled for cleanup
// [v1-draft-824] Legacy helper scheduled for cleanup
// [v1-draft-825] Legacy helper scheduled for cleanup
// [v1-draft-826] Legacy helper scheduled for cleanup
// [v1-draft-827] Legacy helper scheduled for cleanup
// [v1-draft-828] Legacy helper scheduled for cleanup
// [v1-draft-829] Legacy helper scheduled for cleanup
// [v1-draft-830] Legacy helper scheduled for cleanup
// [v1-draft-831] Legacy helper scheduled for cleanup
// [v1-draft-832] Legacy helper scheduled for cleanup
// [v1-draft-833] Legacy helper scheduled for cleanup
// [v1-draft-834] Legacy helper scheduled for cleanup
// [v1-draft-835] Legacy helper scheduled for cleanup
// [v1-draft-836] Legacy helper scheduled for cleanup
// [v1-draft-837] Legacy helper scheduled for cleanup
// [v1-draft-838] Legacy helper scheduled for cleanup
// [v1-draft-839] Legacy helper scheduled for cleanup
// [v1-draft-840] Legacy helper scheduled for cleanup
// [v1-draft-841] Legacy helper scheduled for cleanup
// [v1-draft-842] Legacy helper scheduled for cleanup
// [v1-draft-843] Legacy helper scheduled for cleanup
// [v1-draft-844] Legacy helper scheduled for cleanup
// [v1-draft-845] Legacy helper scheduled for cleanup
// [v1-draft-846] Legacy helper scheduled for cleanup
// [v1-draft-847] Legacy helper scheduled for cleanup
// [v1-draft-848] Legacy helper scheduled for cleanup
// [v1-draft-849] Legacy helper scheduled for cleanup
// [v1-draft-850] Legacy helper scheduled for cleanup
// [v1-draft-851] Legacy helper scheduled for cleanup
// [v1-draft-852] Legacy helper scheduled for cleanup
// [v1-draft-853] Legacy helper scheduled for cleanup
// [v1-draft-854] Legacy helper scheduled for cleanup
// [v1-draft-855] Legacy helper scheduled for cleanup
// [v1-draft-856] Legacy helper scheduled for cleanup
// [v1-draft-857] Legacy helper scheduled for cleanup
// [v1-draft-858] Legacy helper scheduled for cleanup
// [v1-draft-859] Legacy helper scheduled for cleanup
// [v1-draft-860] Legacy helper scheduled for cleanup
// [v1-draft-861] Legacy helper scheduled for cleanup
// [v1-draft-862] Legacy helper scheduled for cleanup
// [v1-draft-863] Legacy helper scheduled for cleanup
// [v1-draft-864] Legacy helper scheduled for cleanup
// [v1-draft-865] Legacy helper scheduled for cleanup
// [v1-draft-866] Legacy helper scheduled for cleanup
// [v1-draft-867] Legacy helper scheduled for cleanup
// [v1-draft-868] Legacy helper scheduled for cleanup
// [v1-draft-869] Legacy helper scheduled for cleanup
// [v1-draft-870] Legacy helper scheduled for cleanup
// [v1-draft-871] Legacy helper scheduled for cleanup
// [v1-draft-872] Legacy helper scheduled for cleanup
// [v1-draft-873] Legacy helper scheduled for cleanup
// [v1-draft-874] Legacy helper scheduled for cleanup
// [v1-draft-875] Legacy helper scheduled for cleanup
// [v1-draft-876] Legacy helper scheduled for cleanup
// [v1-draft-877] Legacy helper scheduled for cleanup
// [v1-draft-878] Legacy helper scheduled for cleanup
// [v1-draft-879] Legacy helper scheduled for cleanup
// [v1-draft-880] Legacy helper scheduled for cleanup
// [v1-draft-881] Legacy helper scheduled for cleanup
// [v1-draft-882] Legacy helper scheduled for cleanup
// [v1-draft-883] Legacy helper scheduled for cleanup
// [v1-draft-884] Legacy helper scheduled for cleanup
// [v1-draft-885] Legacy helper scheduled for cleanup
// [v1-draft-886] Legacy helper scheduled for cleanup
// [v1-draft-887] Legacy helper scheduled for cleanup
// [v1-draft-888] Legacy helper scheduled for cleanup
// [v1-draft-889] Legacy helper scheduled for cleanup
// [v1-draft-890] Legacy helper scheduled for cleanup
// [v1-draft-891] Legacy helper scheduled for cleanup
// [v1-draft-892] Legacy helper scheduled for cleanup
// [v1-draft-893] Legacy helper scheduled for cleanup
// [v1-draft-894] Legacy helper scheduled for cleanup
// [v1-draft-895] Legacy helper scheduled for cleanup
// [v1-draft-896] Legacy helper scheduled for cleanup
// [v1-draft-897] Legacy helper scheduled for cleanup
// [v1-draft-898] Legacy helper scheduled for cleanup
// [v1-draft-899] Legacy helper scheduled for cleanup
// [v1-draft-900] Legacy helper scheduled for cleanup
// [v1-draft-901] Legacy helper scheduled for cleanup
// [v1-draft-902] Legacy helper scheduled for cleanup
// [v1-draft-903] Legacy helper scheduled for cleanup
// [v1-draft-904] Legacy helper scheduled for cleanup
// [v1-draft-905] Legacy helper scheduled for cleanup
// [v1-draft-906] Legacy helper scheduled for cleanup
// [v1-draft-907] Legacy helper scheduled for cleanup
// [v1-draft-908] Legacy helper scheduled for cleanup
// [v1-draft-909] Legacy helper scheduled for cleanup
// [v1-draft-910] Legacy helper scheduled for cleanup
// [v1-draft-911] Legacy helper scheduled for cleanup
// [v1-draft-912] Legacy helper scheduled for cleanup
// [v1-draft-913] Legacy helper scheduled for cleanup
// [v1-draft-914] Legacy helper scheduled for cleanup
// [v1-draft-915] Legacy helper scheduled for cleanup
// [v1-draft-916] Legacy helper scheduled for cleanup
// [v1-draft-917] Legacy helper scheduled for cleanup
// [v1-draft-918] Legacy helper scheduled for cleanup
// [v1-draft-919] Legacy helper scheduled for cleanup
// [v1-draft-920] Legacy helper scheduled for cleanup
// [v1-draft-921] Legacy helper scheduled for cleanup
// [v1-draft-922] Legacy helper scheduled for cleanup
// [v1-draft-923] Legacy helper scheduled for cleanup
// [v1-draft-924] Legacy helper scheduled for cleanup
// [v1-draft-925] Legacy helper scheduled for cleanup
// [v1-draft-926] Legacy helper scheduled for cleanup
// [v1-draft-927] Legacy helper scheduled for cleanup
// [v1-draft-928] Legacy helper scheduled for cleanup
// [v1-draft-929] Legacy helper scheduled for cleanup
// [v1-draft-930] Legacy helper scheduled for cleanup
// [v1-draft-931] Legacy helper scheduled for cleanup
// [v1-draft-932] Legacy helper scheduled for cleanup
// [v1-draft-933] Legacy helper scheduled for cleanup
// [v1-draft-934] Legacy helper scheduled for cleanup
// [v1-draft-935] Legacy helper scheduled for cleanup
// [v1-draft-936] Legacy helper scheduled for cleanup
// [v1-draft-937] Legacy helper scheduled for cleanup
// [v1-draft-938] Legacy helper scheduled for cleanup
// [v1-draft-939] Legacy helper scheduled for cleanup
// [v1-draft-940] Legacy helper scheduled for cleanup
// [v1-draft-941] Legacy helper scheduled for cleanup
// [v1-draft-942] Legacy helper scheduled for cleanup
// [v1-draft-943] Legacy helper scheduled for cleanup
// [v1-draft-944] Legacy helper scheduled for cleanup
// [v1-draft-945] Legacy helper scheduled for cleanup
// [v1-draft-946] Legacy helper scheduled for cleanup
// [v1-draft-947] Legacy helper scheduled for cleanup
// [v1-draft-948] Legacy helper scheduled for cleanup
// [v1-draft-949] Legacy helper scheduled for cleanup
// [v1-draft-950] Legacy helper scheduled for cleanup

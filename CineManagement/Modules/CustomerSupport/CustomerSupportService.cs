using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace CineManagement.Modules.CustomerSupport;

public sealed class CustomerSupportService
{
    private readonly ApplicationDbContext _db;
    private readonly OllamaIntentClient _ollama;

    private static readonly string[] DefaultQuickReplies =
    [
        "Phim nào được đánh giá cao nhất?",
        "Phim nào đang hot?",
        "Lịch chiếu hôm nay",
        "Combo bắp nước",
        "Mã giảm giá hiện có"
    ];

    public CustomerSupportService(ApplicationDbContext db, OllamaIntentClient ollama)
    {
        _db = db;
        _ollama = ollama;
    }

    public async Task<ChatResponse> HandleMessageAsync(
        ChatRequest request,
        string? authenticatedUserId,
        string? authenticatedUserName,
        CancellationToken ct)
    {
        var vnNow = GetVietnamNow();

        var movieTitles = await _db.Movies
            .AsNoTracking()
            .Where(m => m.IsActive)
            .OrderByDescending(m => m.Status == MovieStatus.NowShowing)
            .ThenByDescending(m => m.Rating)
            .Select(m => m.Title)
            .ToListAsync(ct);

        var cinemaNames = await _db.Cinemas
            .AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.Name)
            .Select(c => c.Name)
            .ToListAsync(ct);

        var genreNames = await _db.Genres
            .AsNoTracking()
            .OrderBy(g => g.Name)
            .Select(g => g.Name)
            .ToListAsync(ct);

        var (ctx, poweredBy) = await _ollama.ExtractIntentAsync(request, vnNow, movieTitles, cinemaNames, genreNames, ct);

        return ctx.Intent switch
        {
            "greeting" => BuildGreeting(ctx, authenticatedUserName, poweredBy),
            "smalltalk" => await HandleSmalltalkAsync(request.Message, ctx, authenticatedUserName, movieTitles, poweredBy, ct),
            "movies" => await HandleMoviesAsync(ctx, poweredBy, ct),
            "movie_insights" => await HandleMovieInsightsAsync(ctx, vnNow, poweredBy, ct),
            "movie_detail" => await HandleMovieDetailAsync(ctx, vnNow, poweredBy, ct),
            "showtimes" => await HandleShowtimesAsync(ctx, vnNow, poweredBy, ct),
            "cinemas" => await HandleCinemasAsync(ctx, poweredBy, ct),
            "fnb" => await HandleFnBAsync(ctx, poweredBy, ct),
            "vouchers" => await HandleVouchersAsync(ctx, vnNow, poweredBy, ct),
            "guide" => BuildGuide(ctx, poweredBy),
            "my_bookings" => await HandleMyBookingsAsync(ctx, authenticatedUserId, poweredBy, ct),
            _ => await HandleSmalltalkAsync(request.Message, ctx with { Intent = "smalltalk" }, authenticatedUserName, movieTitles, poweredBy, ct)
        };
    }

    private static ChatResponse BuildGreeting(ChatContext ctx, string? userName, string poweredBy)
    {
        var hello = !string.IsNullOrWhiteSpace(userName)
            ? $"Chào {userName}! "
            : "Chào bạn! ";

        return new ChatResponse(
            Reply: hello + "Mình là trợ lý AI của CineStar. Bạn có thể hỏi mình phim đang hot, phim đánh giá cao, review/nội dung phim, lịch chiếu theo rạp/giờ, combo bắp nước hoặc mã giảm giá nhé!",
            Context: ctx,
            RecentMovies: [],
            Cards: [],
            QuickReplies: DefaultQuickReplies,
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleSmalltalkAsync(
        string message,
        ChatContext ctx,
        string? authenticatedUserName,
        IReadOnlyList<string> movieTitles,
        string poweredBy,
        CancellationToken ct)
    {
        var lower = OllamaIntentClient.NormalizeText(message);

        // Trả lời trực tiếp, chính xác cho câu hỏi danh tính "tôi là ai" / "mình là ai"
        if (lower.Contains("toi la ai") || lower.Contains("minh la ai"))
        {
            var identityReply = !string.IsNullOrWhiteSpace(authenticatedUserName)
                ? $"Bạn đang đăng nhập CineStar với tài khoản \"{authenticatedUserName}\" đó! Bạn muốn mình xem lại vé đã đặt hay gợi ý phim hay hôm nay không?"
                : "Hiện tại bạn đang ghé thăm CineStar với tư cách khách (chưa đăng nhập) nên mình chưa biết tên bạn đâu 😄. Nếu bạn đăng nhập, mình có thể tra cứu lịch sử vé giúp bạn; còn bây giờ bạn muốn mình gợi ý phim đang hot không?";

            var cards = string.IsNullOrWhiteSpace(authenticatedUserName)
                ? new List<ChatCard>
                {
                    new("Đăng nhập tài khoản", "Đăng nhập để xem lịch sử đặt vé & nhận ưu đãi", "CineStar Member", "/Account/Login", "Đăng nhập")
                }
                : new List<ChatCard>
                {
                    new("Lịch sử đặt vé của bạn", "Xem nhanh vé điện tử & mã QR", authenticatedUserName, "/Booking/MyBookings", "Mở lịch sử")
                };

            return new ChatResponse(
                Reply: identityReply,
                Context: ctx,
                RecentMovies: [],
                Cards: cards,
                QuickReplies: ["Phim nào đang hot?", "Phim nào được đánh giá cao nhất?", "Lịch chiếu hôm nay"],
                PoweredBy: poweredBy);
        }

        // Gọi Qwen3 trả lời tự nhiên, ngắn gọn cho các câu hỏi ngoài lề khác
        var aiReply = await _ollama.GenerateSmalltalkReplyAsync(message, authenticatedUserName, movieTitles, ct);
        var reply = !string.IsNullOrWhiteSpace(aiReply)
            ? aiReply
            : "Câu này hơi ngoài lề rạp phim một chút nhưng mình rất vui được trò chuyện cùng bạn! Nếu cần tìm phim đang hot, xem đánh giá phim hay tra lịch chiếu thì cứ nhắn mình nhé.";

        return new ChatResponse(
            Reply: reply,
            Context: ctx,
            RecentMovies: [],
            Cards: [],
            QuickReplies: DefaultQuickReplies,
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleMovieInsightsAsync(ChatContext ctx, DateTime vnNow, string poweredBy, CancellationToken ct)
    {
        var insight = (ctx.InsightType ?? "top_rated").ToLowerInvariant();

        var movies = await _db.Movies
            .AsNoTracking()
            .Include(m => m.Genre)
            .Include(m => m.Reviews.Where(r => r.Status == ReviewStatus.Published))
            .Where(m => m.IsActive && m.Status == MovieStatus.NowShowing)
            .ToListAsync(ct);

        if (movies.Count == 0)
        {
            return new ChatResponse(
                Reply: "Hiện chưa có dữ liệu phim đang chiếu để thống kê.",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: DefaultQuickReplies,
                PoweredBy: poweredBy);
        }

        if (insight == "trending")
        {
            var bookingCounts = await _db.Bookings
                .AsNoTracking()
                .Include(b => b.Showtime)
                .Where(b => b.Showtime != null && b.Status != BookingStatus.Cancelled && b.Status != BookingStatus.Expired)
                .GroupBy(b => b.Showtime!.MovieId)
                .Select(g => new { MovieId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.MovieId, x => x.Count, ct);

            var upcomingCounts = await _db.Showtimes
                .AsNoTracking()
                .Where(s => s.Status == ShowtimeStatus.Available && s.StartTime >= vnNow)
                .GroupBy(s => s.MovieId)
                .Select(g => new { MovieId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.MovieId, x => x.Count, ct);

            var ranked = movies
                .Select(m => new
                {
                    Movie = m,
                    Bookings = bookingCounts.GetValueOrDefault(m.MovieId, 0),
                    Showtimes = upcomingCounts.GetValueOrDefault(m.MovieId, 0),
                    ReviewCount = m.Reviews.Count
                })
                .OrderByDescending(x => x.Bookings)
                .ThenByDescending(x => x.Movie.Rating)
                .ThenByDescending(x => x.Showtimes)
                .Take(5)
                .ToList();

            var cards = ranked.Select((x, idx) => new ChatCard(
                Title: $"#{idx + 1} {x.Movie.Title}",
                Subtitle: $"{x.Movie.Genre?.Name ?? "Phim rạp"} • {x.Movie.Duration} phút • {x.Movie.AgeRating ?? "P"}",
                Meta: $"★ {x.Movie.Rating:0.0}/5 • {x.Bookings} đơn đặt • {x.Showtimes} suất sắp chiếu",
                Url: $"/Home/MovieDetail/{x.Movie.MovieId}",
                ActionLabel: "Xem & đặt vé",
                Badge: idx == 0 ? "Hot nhất" : "Đang hot")).ToList();

            var titles = ranked.Select(x => x.Movie.Title).ToList();
            var top = ranked[0];
            var reply =
                $"Dựa trên lượt đặt vé và đánh giá thực tế trên hệ thống, top phim đang hot nhất hiện tại là:\n" +
                string.Join("\n", ranked.Select((x, i) => $"{i + 1}. {x.Movie.Title} — ★ {x.Movie.Rating:0.0}/5 ({x.Bookings} đơn đặt, {x.Showtimes} suất sắp chiếu)")) +
                $"\n\nBạn muốn xem lịch chiếu hoặc nội dung chi tiết của \"{top.Movie.Title}\" hay phim số mấy?";

            return new ChatResponse(
                Reply: reply,
                Context: ctx with { Intent = "movie_insights", InsightType = "trending" },
                RecentMovies: titles,
                Cards: cards,
                QuickReplies: ["Phim thứ 1 mai có suất nào?", $"Review phim {top.Movie.Title}", "Phim nào được đánh giá cao nhất?"],
                PoweredBy: poweredBy);
        }

        if (insight == "family")
        {
            var familyMovies = movies
                .Where(m => string.Equals(m.AgeRating, "P", StringComparison.OrdinalIgnoreCase)
                    || (m.Genre != null && OllamaIntentClient.NormalizeText(m.Genre.Name).Contains("hoat hinh")))
                .OrderByDescending(m => m.Rating)
                .Take(5)
                .ToList();

            if (familyMovies.Count == 0)
                familyMovies = movies.OrderByDescending(m => m.Rating).Take(4).ToList();

            var cards = familyMovies.Select(m => new ChatCard(
                Title: m.Title,
                Subtitle: $"{m.Genre?.Name ?? "Gia đình"} • {m.Duration} phút • Phân loại {m.AgeRating ?? "P"}",
                Meta: $"★ {m.Rating:0.0}/5 • {m.Reviews.Count} đánh giá",
                Url: $"/Home/MovieDetail/{m.MovieId}",
                ActionLabel: "Xem chi tiết",
                Badge: "Gia đình / P")).ToList();

            var titles = familyMovies.Select(m => m.Title).ToList();
            return new ChatResponse(
                Reply: $"Các phim phù hợp cho gia đình và trẻ em (phân loại P / Hoạt hình) đang chiếu gồm: {string.Join(", ", titles.Select((t, i) => $"{i + 1}. {t}"))}. Bạn muốn xem lịch chiếu phim nào?",
                Context: ctx with { Intent = "movie_insights", InsightType = "family" },
                RecentMovies: titles,
                Cards: cards,
                QuickReplies: ["Phim thứ 1 hôm nay có suất nào?", "Combo bắp nước"],
                PoweredBy: poweredBy);
        }

        if (insight == "short")
        {
            var shortMovies = movies.OrderBy(m => m.Duration).Take(5).ToList();
            var cards = shortMovies.Select(m => new ChatCard(
                Title: m.Title,
                Subtitle: $"{m.Genre?.Name ?? "Phim rạp"} • {m.Duration} phút • {m.AgeRating ?? "P"}",
                Meta: $"★ {m.Rating:0.0}/5 • {m.Format ?? "2D"}",
                Url: $"/Home/MovieDetail/{m.MovieId}",
                ActionLabel: "Xem lịch chiếu",
                Badge: $"{m.Duration} phút")).ToList();

            var titles = shortMovies.Select(m => m.Title).ToList();
            return new ChatResponse(
                Reply: $"Nếu bạn muốn xem phim gọn gàng không quá dài, đây là các phim có thời lượng ngắn nhất đang chiếu: {string.Join(", ", shortMovies.Select((m, i) => $"{i + 1}. {m.Title} ({m.Duration} phút)"))}.",
                Context: ctx with { Intent = "movie_insights", InsightType = "short" },
                RecentMovies: titles,
                Cards: cards,
                QuickReplies: ["Phim thứ 1 hôm nay có suất nào?", "Phim nào đang hot?"],
                PoweredBy: poweredBy);
        }

        // Default: top_rated / reviews (Phim được đánh giá tích cực nhất)
        var topRated = movies
            .Select(m =>
            {
                var positiveReviews = m.Reviews.Where(r => r.Rating >= 4).OrderByDescending(r => r.Rating).ThenByDescending(r => r.CreatedAt).ToList();
                var avg = m.Reviews.Count > 0 ? Math.Round(m.Reviews.Average(r => r.Rating), 1) : (double)m.Rating;
                var highlight = positiveReviews.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Comment))?.Comment;
                return new { Movie = m, Avg = avg, ReviewCount = m.Reviews.Count, PositiveCount = positiveReviews.Count, Highlight = highlight };
            })
            .OrderByDescending(x => x.Movie.Rating)
            .ThenByDescending(x => x.PositiveCount)
            .Take(5)
            .ToList();

        var ratedCards = topRated.Select((x, idx) => new ChatCard(
            Title: $"#{idx + 1} {x.Movie.Title}",
            Subtitle: !string.IsNullOrWhiteSpace(x.Highlight)
                ? $"“{Truncate(x.Highlight, 75)}”"
                : $"{x.Movie.Genre?.Name ?? "Phim rạp"} • {x.Movie.Duration} phút",
            Meta: $"★ {x.Movie.Rating:0.0}/5 • {x.ReviewCount} đánh giá ({x.PositiveCount} tích cực)",
            Url: $"/Home/MovieDetail/{x.Movie.MovieId}",
            ActionLabel: "Xem review & lịch",
            Badge: $"★ {x.Movie.Rating:0.0}")).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Những phim đang chiếu nhận được đánh giá tích cực nhất từ khán giả CineStar:");
        for (int i = 0; i < topRated.Count; i++)
        {
            var x = topRated[i];
            sb.Append($"{i + 1}. {x.Movie.Title} (★ {x.Movie.Rating:0.0}/5, {x.PositiveCount}/{x.ReviewCount} đánh giá 4–5★)");
            if (!string.IsNullOrWhiteSpace(x.Highlight) && i < 2)
                sb.Append($" — \"{Truncate(x.Highlight, 65)}\"");
            sb.AppendLine();
        }
        sb.Append("Bạn muốn xem chi tiết hay lịch chiếu của phim nào?");

        var ratedTitles = topRated.Select(x => x.Movie.Title).ToList();
        return new ChatResponse(
            Reply: sb.ToString().Trim(),
            Context: ctx with { Intent = "movie_insights", InsightType = insight },
            RecentMovies: ratedTitles,
            Cards: ratedCards,
            QuickReplies: ["Phim thứ 1 mai có suất nào?", "Phim nào đang hot?", "Phim cho gia đình"],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleMovieDetailAsync(ChatContext ctx, DateTime vnNow, string poweredBy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ctx.Movie))
            return await HandleMoviesAsync(ctx, poweredBy, ct);

        var movies = await _db.Movies
            .AsNoTracking()
            .Include(m => m.Genre)
            .Include(m => m.Reviews.Where(r => r.Status == ReviewStatus.Published))
            .Where(m => m.IsActive)
            .ToListAsync(ct);

        var targetNorm = OllamaIntentClient.NormalizeText(ctx.Movie);
        var movie = movies.FirstOrDefault(m => OllamaIntentClient.NormalizeText(m.Title).Contains(targetNorm, StringComparison.Ordinal))
            ?? movies.FirstOrDefault(m => string.Equals(m.Title, OllamaIntentClient.FindFuzzyMatch(targetNorm, movies.Select(x => x.Title).ToList()), StringComparison.OrdinalIgnoreCase));

        if (movie is null)
        {
            return new ChatResponse(
                Reply: $"Mình chưa tìm thấy phim \"{ctx.Movie}\" trong hệ thống. Bạn thử xem danh sách phim đang chiếu nhé!",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: ["Gợi ý phim đang chiếu", "Phim nào đang hot?"],
                PoweredBy: poweredBy);
        }

        var nextShowtimes = await _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Room)!.ThenInclude(r => r!.Cinema)
            .Where(s => s.MovieId == movie.MovieId && s.Status == ShowtimeStatus.Available && s.StartTime >= vnNow.AddMinutes(-5))
            .OrderBy(s => s.StartTime)
            .Take(2)
            .ToListAsync(ct);

        var reviews = movie.Reviews.OrderByDescending(r => r.Rating).ThenByDescending(r => r.CreatedAt).ToList();
        var positiveCount = reviews.Count(r => r.Rating >= 4);

        var sb = new StringBuilder();
        sb.AppendLine($"🎬 {movie.Title} ({movie.Format ?? "2D"} • {movie.Duration} phút • {movie.AgeRating ?? "P"})");
        if (movie.Genre is not null) sb.AppendLine($"• Thể loại: {movie.Genre.Name} | Quốc gia: {movie.Country ?? "Đang cập nhật"}");
        if (!string.IsNullOrWhiteSpace(movie.Director)) sb.AppendLine($"• Đạo diễn: {movie.Director}");
        if (!string.IsNullOrWhiteSpace(movie.Actors)) sb.AppendLine($"• Diễn viên: {Truncate(movie.Actors, 110)}");
        sb.AppendLine($"• Đánh giá: ★ {movie.Rating:0.0}/5 ({reviews.Count} nhận xét, {positiveCount} tích cực 4–5★)");
        if (!string.IsNullOrWhiteSpace(movie.Description))
            sb.AppendLine($"• Nội dung: {Truncate(movie.Description, 220)}");

        var topComment = reviews.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Comment));
        if (topComment is not null)
            sb.AppendLine($"• Nhận xét nổi bật ({topComment.Rating}★): \"{Truncate(topComment.Comment!, 110)}\"");

        var cards = new List<ChatCard>
        {
            new(
                Title: movie.Title,
                Subtitle: $"{movie.Genre?.Name ?? "Phim rạp"} • {movie.Duration} phút • {movie.AgeRating ?? "P"}",
                Meta: $"★ {movie.Rating:0.0}/5 • {movie.SubtitleType ?? "Phụ đề"}",
                Url: $"/Home/MovieDetail/{movie.MovieId}",
                ActionLabel: "Trang chi tiết phim",
                Badge: movie.Status == MovieStatus.NowShowing ? "Đang chiếu" : "Sắp chiếu")
        };

        foreach (var s in nextShowtimes)
        {
            cards.Add(new ChatCard(
                Title: $"Suất gần nhất: {s.StartTime:HH:mm dd/MM}",
                Subtitle: $"{s.Room?.Cinema?.Name ?? "CineStar"} • {s.Room?.RoomName ?? "Phòng chiếu"} ({s.Format})",
                Meta: $"Giá từ {s.TicketPrice:N0} đ",
                Url: $"/Booking/SelectSeat?showtimeId={s.ShowtimeId}",
                ActionLabel: "Chọn ghế ngay",
                Badge: "Còn vé"));
        }

        return new ChatResponse(
            Reply: sb.ToString().Trim(),
            Context: ctx with { Intent = "movie_detail", Movie = movie.Title },
            RecentMovies: [movie.Title],
            Cards: cards,
            QuickReplies: [$"Lịch chiếu ngày mai phim {movie.Title}", "Phim nào được đánh giá cao nhất?", "Combo bắp nước"],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleMoviesAsync(ChatContext ctx, string poweredBy, CancellationToken ct)
    {
        var query = _db.Movies
            .AsNoTracking()
            .Include(m => m.Genre)
            .Where(m => m.IsActive);

        if (string.Equals(ctx.MovieStatus, "ComingSoon", StringComparison.OrdinalIgnoreCase))
            query = query.Where(m => m.Status == MovieStatus.ComingSoon);
        else
            query = query.Where(m => m.Status == MovieStatus.NowShowing);

        if (!string.IsNullOrWhiteSpace(ctx.Genre))
        {
            var gNorm = OllamaIntentClient.NormalizeText(ctx.Genre);
            var allMovies = await query.ToListAsync(ct);
            allMovies = allMovies
                .Where(m => m.Genre != null && OllamaIntentClient.NormalizeText(m.Genre.Name).Contains(gNorm, StringComparison.Ordinal))
                .OrderByDescending(m => m.Rating)
                .Take(6)
                .ToList();

            return FormatMoviesResponse(allMovies, ctx, poweredBy);
        }

        var movies = await query
            .OrderByDescending(m => m.Rating)
            .ThenBy(m => m.Title)
            .Take(6)
            .ToListAsync(ct);

        return FormatMoviesResponse(movies, ctx, poweredBy);
    }

    private static ChatResponse FormatMoviesResponse(List<Movie> movies, ChatContext ctx, string poweredBy)
    {
        var statusLabel = string.Equals(ctx.MovieStatus, "ComingSoon", StringComparison.OrdinalIgnoreCase)
            ? "sắp chiếu"
            : "đang chiếu";

        if (movies.Count == 0)
        {
            var genrePart = !string.IsNullOrWhiteSpace(ctx.Genre) ? $" thể loại {ctx.Genre}" : "";
            return new ChatResponse(
                Reply: $"Hiện chưa có phim {statusLabel}{genrePart} phù hợp trong hệ thống. Bạn có thể xem tất cả phim đang chiếu nhé.",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: ["Gợi ý phim đang chiếu", "Phim sắp chiếu", "Lịch chiếu hôm nay"],
                PoweredBy: poweredBy);
        }

        var cards = movies.Select(m => new ChatCard(
            Title: m.Title,
            Subtitle: $"{m.Genre?.Name ?? "Phim chiếu rạp"} • {m.Duration} phút • {m.AgeRating ?? "P"}",
            Meta: m.Rating > 0 ? $"★ {m.Rating:0.0}/5 • {m.Format ?? "2D"}" : (m.Format ?? "2D"),
            Url: $"/Home/MovieDetail/{m.MovieId}",
            ActionLabel: "Xem phim & lịch",
            Badge: statusLabel == "sắp chiếu" ? "Sắp chiếu" : "Đang chiếu")).ToList();

        var titles = movies.Select(m => m.Title).ToList();
        var sb = new StringBuilder();
        sb.Append($"Hiện có {movies.Count} phim {statusLabel}");
        if (!string.IsNullOrWhiteSpace(ctx.Genre))
            sb.Append($" thuộc thể loại {ctx.Genre}");
        sb.Append(": ");
        sb.Append(string.Join(", ", titles.Select((t, i) => $"{i + 1}. {t}")));
        sb.Append(". Bạn muốn xem lịch chiếu hay review phim nào (vd: \"Phim thứ 2 mai có suất nào?\")?");

        return new ChatResponse(
            Reply: sb.ToString(),
            Context: ctx with { Intent = "movies" },
            RecentMovies: titles,
            Cards: cards,
            QuickReplies:
            [
                "Phim thứ 1 mai có suất nào?",
                "Phim thứ 2 nói về gì?",
                "Phim nào đang hot?"
            ],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleShowtimesAsync(ChatContext ctx, DateTime vnNow, string poweredBy, CancellationToken ct)
    {
        var query = _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Movie)!.ThenInclude(m => m!.Genre)
            .Include(s => s.Room)!.ThenInclude(r => r!.Cinema)
            .Where(s => s.Status == ShowtimeStatus.Available && s.StartTime >= vnNow.AddMinutes(-5));

        DateTime? targetDate = null;
        if (!string.IsNullOrWhiteSpace(ctx.Date) &&
            DateTime.TryParseExact(ctx.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            targetDate = d.Date;
            var nextDay = targetDate.Value.AddDays(1);
            query = query.Where(s => s.StartTime >= targetDate.Value && s.StartTime < nextDay);
        }

        var showtimes = await query
            .OrderBy(s => s.StartTime)
            .Take(200)
            .ToListAsync(ct);

        if (!string.IsNullOrWhiteSpace(ctx.Movie))
        {
            var mNorm = OllamaIntentClient.NormalizeText(ctx.Movie);
            showtimes = showtimes
                .Where(s => s.Movie != null && OllamaIntentClient.NormalizeText(s.Movie.Title).Contains(mNorm, StringComparison.Ordinal))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(ctx.Genre))
        {
            var gNorm = OllamaIntentClient.NormalizeText(ctx.Genre);
            showtimes = showtimes
                .Where(s => s.Movie?.Genre != null && OllamaIntentClient.NormalizeText(s.Movie.Genre.Name).Contains(gNorm, StringComparison.Ordinal))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(ctx.Cinema))
        {
            var cNorm = OllamaIntentClient.NormalizeText(ctx.Cinema);
            showtimes = showtimes
                .Where(s => s.Room?.Cinema != null && (
                    OllamaIntentClient.NormalizeText(s.Room.Cinema.Name).Contains(cNorm, StringComparison.Ordinal) ||
                    OllamaIntentClient.NormalizeText(s.Room.Cinema.Name).Contains(cNorm.Replace("cinestar", "").Trim(), StringComparison.Ordinal)))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(ctx.AfterTime) &&
            TimeSpan.TryParseExact(ctx.AfterTime, @"hh\:mm", CultureInfo.InvariantCulture, out var afterTs))
        {
            showtimes = showtimes.Where(s => s.StartTime.TimeOfDay >= afterTs).ToList();
        }

        var topShowtimes = showtimes.Take(6).ToList();
        if (topShowtimes.Count == 0)
        {
            var filters = new List<string>();
            if (!string.IsNullOrWhiteSpace(ctx.Movie)) filters.Add($"phim \"{ctx.Movie}\"");
            if (!string.IsNullOrWhiteSpace(ctx.Genre)) filters.Add($"thể loại {ctx.Genre}");
            if (!string.IsNullOrWhiteSpace(ctx.Cinema)) filters.Add($"rạp {ctx.Cinema}");
            if (targetDate.HasValue) filters.Add($"ngày {targetDate:dd/MM/yyyy}");
            if (!string.IsNullOrWhiteSpace(ctx.AfterTime)) filters.Add($"sau {ctx.AfterTime}");

            var filterDesc = filters.Count > 0 ? string.Join(", ", filters) : "yêu cầu này";
            return new ChatResponse(
                Reply: $"Mình chưa tìm thấy suất chiếu còn vé cho {filterDesc}. Bạn thử xem lịch ngày mai hoặc danh sách phim đang chiếu nhé.",
                Context: ctx with { Intent = "showtimes" },
                RecentMovies: [],
                Cards: [],
                QuickReplies: ["Lịch chiếu ngày mai", "Phim nào đang hot?", "Danh sách chi nhánh rạp"],
                PoweredBy: poweredBy);
        }

        var cards = topShowtimes.Select(s => new ChatCard(
            Title: $"{s.Movie?.Title ?? "Suất chiếu"} — {s.StartTime:HH:mm}",
            Subtitle: $"{s.Room?.Cinema?.Name ?? "CineStar"} • {s.Room?.RoomName ?? "Phòng chiếu"} ({s.Format})",
            Meta: $"Ngày {s.StartTime:dd/MM/yyyy} • Giá từ {s.TicketPrice:N0} đ",
            Url: $"/Booking/SelectSeat?showtimeId={s.ShowtimeId}",
            ActionLabel: "Chọn ghế",
            Badge: s.StartTime.Date == vnNow.Date ? "Hôm nay" : s.StartTime.ToString("dd/MM"))).ToList();

        var distinctMovies = topShowtimes
            .Select(s => s.Movie?.Title)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct()
            .Take(8)
            .Cast<string>()
            .ToList();

        var summary = new StringBuilder();
        summary.Append($"Tìm thấy {showtimes.Count} suất chiếu còn vé");
        if (!string.IsNullOrWhiteSpace(ctx.Movie)) summary.Append($" cho phim {ctx.Movie}");
        if (!string.IsNullOrWhiteSpace(ctx.Genre)) summary.Append($" thể loại {ctx.Genre}");
        if (!string.IsNullOrWhiteSpace(ctx.Cinema)) summary.Append($" tại {ctx.Cinema}");
        if (targetDate.HasValue) summary.Append($" ngày {targetDate:dd/MM/yyyy}");
        if (!string.IsNullOrWhiteSpace(ctx.AfterTime)) summary.Append($" từ {ctx.AfterTime}");
        summary.Append($". Dưới đây là {topShowtimes.Count} suất sớm nhất, bạn bấm \"Chọn ghế\" để đặt trực tiếp nhé.");

        return new ChatResponse(
            Reply: summary.ToString(),
            Context: ctx with { Intent = "showtimes" },
            RecentMovies: distinctMovies,
            Cards: cards,
            QuickReplies: ["Sau 8 giờ tối thì sao?", "Combo bắp nước", "Mã giảm giá hiện có"],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleCinemasAsync(ChatContext ctx, string poweredBy, CancellationToken ct)
    {
        var cinemas = await _db.Cinemas
            .AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.CinemaId)
            .ToListAsync(ct);

        if (cinemas.Count == 0)
        {
            return new ChatResponse(
                Reply: "Hiện chưa có dữ liệu chi nhánh rạp trong hệ thống.",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: DefaultQuickReplies,
                PoweredBy: poweredBy);
        }

        var cards = cinemas.Select(c => new ChatCard(
            Title: c.Name,
            Subtitle: $"{c.Address}, {c.City}",
            Meta: !string.IsNullOrWhiteSpace(c.Hotline) ? $"Hotline: {c.Hotline}" : "CineStar Cinema",
            Url: "/",
            ActionLabel: "Xem lịch chiếu",
            Badge: c.Code)).ToList();

        return new ChatResponse(
            Reply: $"Hệ thống hiện có {cinemas.Count} chi nhánh đang hoạt động: {string.Join(", ", cinemas.Select(c => c.Name))}. Bạn muốn xem lịch chiếu tại rạp nào?",
            Context: ctx with { Intent = "cinemas" },
            RecentMovies: [],
            Cards: cards,
            QuickReplies: cinemas.Take(3).Select(c => $"Lịch chiếu ngày mai tại {c.Name}").ToList(),
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleFnBAsync(ChatContext ctx, string poweredBy, CancellationToken ct)
    {
        var items = await _db.FoodItems
            .AsNoTracking()
            .Where(f => f.IsAvailable)
            .OrderBy(f => f.Category)
            .ThenBy(f => f.Price)
            .Take(8)
            .ToListAsync(ct);

        if (items.Count == 0)
        {
            return new ChatResponse(
                Reply: "Hiện chưa có món bắp nước nào đang mở bán.",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: DefaultQuickReplies,
                PoweredBy: poweredBy);
        }

        var cards = items.Select(f => new ChatCard(
            Title: f.Name,
            Subtitle: !string.IsNullOrWhiteSpace(f.Description) ? f.Description : f.Category.ToString(),
            Meta: $"{f.Price:N0} đ",
            Url: "/",
            ActionLabel: "Chọn phim để đặt kèm",
            Badge: f.Category == FoodCategory.Combo ? "Combo" : null)).ToList();

        return new ChatResponse(
            Reply: $"Hiện có {items.Count} món bắp nước & combo đang phục vụ (giá từ {items.Min(i => i.Price):N0} đ). Bạn sẽ chọn bắp nước ở bước tiếp theo sau khi chọn ghế.",
            Context: ctx with { Intent = "fnb" },
            RecentMovies: [],
            Cards: cards,
            QuickReplies: ["Lịch chiếu ngày mai", "Mã giảm giá hiện có", "Hướng dẫn đặt vé"],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleVouchersAsync(ChatContext ctx, DateTime vnNow, string poweredBy, CancellationToken ct)
    {
        var vouchers = await _db.Vouchers
            .AsNoTracking()
            .Where(v => v.IsActive && v.ValidFrom <= vnNow && v.ValidTo >= vnNow && (v.UsageLimit == null || v.UsedCount < v.UsageLimit))
            .OrderBy(v => v.ValidTo)
            .Take(6)
            .ToListAsync(ct);

        if (vouchers.Count == 0)
        {
            return new ChatResponse(
                Reply: "Hiện chưa có mã giảm giá nào đang hoạt động. Bạn nhớ ghé lại sau để cập nhật ưu đãi mới nhé!",
                Context: ctx,
                RecentMovies: [],
                Cards: [],
                QuickReplies: DefaultQuickReplies,
                PoweredBy: poweredBy);
        }

        var cards = vouchers.Select(v =>
        {
            var discountText = v.DiscountType == DiscountType.Percent
                ? $"Giảm {v.DiscountPercent:0}%" + (v.MaxDiscountAmount.HasValue ? $" (tối đa {v.MaxDiscountAmount:N0} đ)" : "")
                : $"Giảm {v.DiscountAmount:N0} đ";

            return new ChatCard(
                Title: $"Mã: {v.Code}",
                Subtitle: v.Description ?? discountText,
                Meta: $"{discountText} • Đơn tối thiểu {v.MinOrderAmount:N0} đ • HSD {v.ValidTo:dd/MM/yyyy}",
                Url: "/",
                ActionLabel: "Đặt vé ngay",
                Badge: "Đang hiệu lực");
        }).ToList();

        return new ChatResponse(
            Reply: $"Hiện có {vouchers.Count} mã giảm giá đang áp dụng được ở bước thanh toán (Checkout). Bạn nhập đúng mã khi thanh toán để được trừ tiền nhé.",
            Context: ctx with { Intent = "vouchers" },
            RecentMovies: [],
            Cards: cards,
            QuickReplies: ["Hướng dẫn đặt vé", "Phim nào đang hot?", "Combo bắp nước"],
            PoweredBy: poweredBy);
    }

    private static ChatResponse BuildGuide(ChatContext ctx, string poweredBy)
    {
        var reply =
            "Hướng dẫn đặt vé tại CineStar:\n" +
            "1. Chọn phim và suất chiếu phù hợp (hoặc nhờ mình tìm giúp).\n" +
            "2. Chọn ghế trống trên sơ đồ — ghế sẽ được giữ tối đa 10 phút.\n" +
            "3. Chọn thêm bắp nước/combo (không bắt buộc).\n" +
            "4. Nhập mã giảm giá (nếu có) và thanh toán qua VietQR Napas247.\n" +
            "5. Vé điện tử kèm mã QR sẽ được gửi qua email và hiển thị trong mục \"Lịch sử đặt vé\".";

        return new ChatResponse(
            Reply: reply,
            Context: ctx with { Intent = "guide" },
            RecentMovies: [],
            Cards:
            [
                new ChatCard("Lịch sử đặt vé", "Xem lại vé điện tử & mã QR đã mua", "Yêu cầu đăng nhập", "/Booking/MyBookings", "Mở lịch sử"),
                new ChatCard("Trang chủ phim", "Xem phim đang chiếu và sắp chiếu", "CineStar", "/", "Xem phim")
            ],
            QuickReplies: ["Phim nào đang hot?", "Mã giảm giá hiện có", "Vé của tôi"],
            PoweredBy: poweredBy);
    }

    private async Task<ChatResponse> HandleMyBookingsAsync(ChatContext ctx, string? authenticatedUserId, string poweredBy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(authenticatedUserId))
        {
            return new ChatResponse(
                Reply: "Để xem vé đã đặt, bạn vui lòng đăng nhập trước nhé. Vì lý do bảo mật, mình chỉ tra cứu được đơn hàng thuộc chính tài khoản đang đăng nhập.",
                Context: ctx with { Intent = "my_bookings" },
                RecentMovies: [],
                Cards:
                [
                    new ChatCard("Đăng nhập", "Đăng nhập để xem lịch sử vé và mã QR", "Bảo mật tài khoản", "/Account/Login", "Đăng nhập ngay")
                ],
                QuickReplies: ["Phim nào đang hot?", "Hướng dẫn đặt vé"],
                PoweredBy: poweredBy);
        }

        var bookings = await _db.Bookings
            .AsNoTracking()
            .Include(b => b.Showtime)!.ThenInclude(s => s!.Movie)
            .Include(b => b.Showtime)!.ThenInclude(s => s!.Room)!.ThenInclude(r => r!.Cinema)
            .Where(b => b.UserId == authenticatedUserId)
            .OrderByDescending(b => b.BookingTime)
            .Take(3)
            .ToListAsync(ct);

        if (bookings.Count == 0)
        {
            return new ChatResponse(
                Reply: "Tài khoản của bạn chưa có đơn đặt vé nào. Bạn muốn mình gợi ý phim đang hot không?",
                Context: ctx with { Intent = "my_bookings" },
                RecentMovies: [],
                Cards: [],
                QuickReplies: ["Phim nào đang hot?", "Phim nào được đánh giá cao nhất?"],
                PoweredBy: poweredBy);
        }

        var cards = bookings.Select(b => new ChatCard(
            Title: $"{b.Showtime?.Movie?.Title ?? "Đơn vé"} ({b.BookingCode})",
            Subtitle: $"{b.Showtime?.Room?.Cinema?.Name ?? "CineStar"} • {b.Showtime?.StartTime:dd/MM/yyyy HH:mm}",
            Meta: $"Tổng tiền {b.FinalAmount:N0} đ • Trạng thái: {b.Status}",
            Url: "/Booking/MyBookings",
            ActionLabel: "Xem chi tiết vé",
            Badge: b.Status == BookingStatus.Confirmed ? "Đã xác nhận" : b.Status.ToString())).ToList();

        return new ChatResponse(
            Reply: $"Mình tìm thấy {bookings.Count} đơn đặt vé gần nhất của bạn. Bấm vào từng đơn để mở mã QR check-in nhé.",
            Context: ctx with { Intent = "my_bookings" },
            RecentMovies: [],
            Cards: cards,
            QuickReplies: ["Lịch chiếu ngày mai", "Combo bắp nước"],
            PoweredBy: poweredBy);
    }

    private static string Truncate(string value, int maxLength)
    {
        var clean = value.Trim();
        return clean.Length <= maxLength ? clean : clean[..(maxLength - 1)].TrimEnd() + "…";
    }

    private static DateTime GetVietnamNow()
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        }
        catch
        {
            return DateTime.UtcNow.AddHours(7);
        }
    }
}

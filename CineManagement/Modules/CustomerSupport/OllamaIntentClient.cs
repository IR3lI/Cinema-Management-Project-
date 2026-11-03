using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CineManagement.Modules.CustomerSupport;

public sealed class OllamaIntentClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object IntentSchema = new
    {
        type = "object",
        properties = new
        {
            intent = new
            {
                type = "string",
                @enum = new[]
                {
                    "greeting",
                    "smalltalk",
                    "movies",
                    "movie_insights",
                    "movie_detail",
                    "showtimes",
                    "cinemas",
                    "fnb",
                    "vouchers",
                    "guide",
                    "my_bookings",
                    "unknown"
                }
            },
            followUp = new { type = "boolean" },
            movie = new { type = new[] { "string", "null" } },
            genre = new { type = new[] { "string", "null" } },
            cinema = new { type = new[] { "string", "null" } },
            date = new { type = new[] { "string", "null" } },
            afterTime = new { type = new[] { "string", "null" } },
            movieStatus = new { type = new[] { "string", "null" }, @enum = new object?[] { "NowShowing", "ComingSoon", null } },
            insightType = new { type = new[] { "string", "null" }, @enum = new object?[] { "top_rated", "trending", "family", "short", "reviews", null } }
        },
        required = new[] { "intent", "followUp" },
        additionalProperties = false
    };

    private static readonly object SmalltalkSchema = new
    {
        type = "object",
        properties = new
        {
            reply = new { type = "string" }
        },
        required = new[] { "reply" },
        additionalProperties = false
    };

    private readonly HttpClient _http;
    private readonly OllamaOptions _options;
    private readonly ILogger<OllamaIntentClient> _logger;

    public OllamaIntentClient(
        HttpClient http,
        IOptions<OllamaOptions> options,
        ILogger<OllamaIntentClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<(bool Ok, string Model, string? Error)> CheckHealthAsync(CancellationToken ct)
    {
        if (!_options.Enabled)
            return (false, _options.Model, "Ollama đang tắt trong cấu hình.");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var res = await _http.GetAsync("api/tags", cts.Token);
            if (!res.IsSuccessStatusCode)
                return (false, _options.Model, $"HTTP {(int)res.StatusCode}");

            return (true, _options.Model, null);
        }
        catch (Exception ex)
        {
            return (false, _options.Model, ex.Message);
        }
    }

    public async Task<(ChatContext Context, string PoweredBy)> ExtractIntentAsync(
        ChatRequest request,
        DateTime localNow,
        IReadOnlyList<string> movieTitles,
        IReadOnlyList<string> cinemaNames,
        IReadOnlyList<string> genreNames,
        CancellationToken ct)
    {
        if (!_options.Enabled)
        {
            return (HeuristicExtract(request, localNow, movieTitles, cinemaNames, genreNames), "fallback");
        }

        try
        {
            var systemPrompt = BuildSystemPrompt(localNow, cinemaNames, genreNames, request.Context, request.RecentMovies);
            var messages = new List<object>
            {
                new { role = "system", content = systemPrompt }
            };

            if (request.History is { Length: > 0 })
            {
                foreach (var turn in request.History.TakeLast(4))
                {
                    if (!string.IsNullOrWhiteSpace(turn.Question))
                        messages.Add(new { role = "user", content = turn.Question.Trim() });
                    if (!string.IsNullOrWhiteSpace(turn.Reply))
                        messages.Add(new { role = "assistant", content = turn.Reply.Trim() });
                }
            }

            messages.Add(new { role = "user", content = request.Message.Trim() });

            var payload = new
            {
                model = _options.Model,
                stream = false,
                think = _options.Think,
                keep_alive = "30m",
                format = IntentSchema,
                options = new
                {
                    temperature = 0.0,
                    num_ctx = 1024,
                    num_predict = 140
                },
                messages
            };

            using var response = await _http.PostAsJsonAsync("api/chat", payload, ct);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadFromJsonAsync<OllamaChatApiResponse>(JsonOptions, ct);
            var raw = body?.Message?.Content?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidOperationException("Ollama trả về nội dung rỗng.");

            raw = StripThinkAndFences(raw);
            var parsed = JsonSerializer.Deserialize<ChatContext>(raw, JsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Intent))
                throw new InvalidOperationException("Không parse được JSON intent từ Ollama.");

            var normalized = MergeContext(parsed, request, localNow, movieTitles, cinemaNames, genreNames);
            return (normalized, $"ollama:{_options.Model}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[CustomerSupport] Không gọi được Ollama ({BaseUrl}, model={Model}), chuyển sang bộ phân tích dự phòng.", _options.BaseUrl, _options.Model);
            return (HeuristicExtract(request, localNow, movieTitles, cinemaNames, genreNames), "fallback");
        }
    }

    public async Task<string?> GenerateSmalltalkReplyAsync(
        string userMessage,
        string? authenticatedUserName,
        IReadOnlyList<string> topMovieTitles,
        CancellationToken ct)
    {
        if (!_options.Enabled)
            return null;

        try
        {
            var identityHint = !string.IsNullOrWhiteSpace(authenticatedUserName)
                ? $"Khách hiện đang đăng nhập với tài khoản: {authenticatedUserName}."
                : "Khách hiện chưa đăng nhập (đang là khách vãng lai).";

            var movieHint = topMovieTitles.Count > 0
                ? $"Một vài phim nổi bật đang chiếu tại rạp: {string.Join(", ", topMovieTitles.Take(3))}."
                : "";

            var sys =
                "/no_think\n" +
                "Bạn là trợ lý ảo thân thiện, ấm áp, dí dỏm vừa phải của rạp chiếu phim CineStar. " +
                "Trả lời bằng TIẾNG VIỆT tự nhiên (1-3 câu ngắn gọn) cho câu nói ngoài lề của khách, rồi khéo léo gợi ý xem phim để thư giãn. " +
                "KHÔNG suy nghĩ bằng tiếng Anh, KHÔNG bịa lịch chiếu hay giá vé. Trả về JSON {\"reply\": \"...\"}. " +
                identityHint + " " + movieHint;

            var payload = new
            {
                model = _options.Model,
                stream = false,
                think = false,
                keep_alive = "30m",
                format = SmalltalkSchema,
                options = new
                {
                    temperature = 0.5,
                    num_ctx = 1024,
                    num_predict = 160
                },
                messages = new object[]
                {
                    new { role = "system", content = sys },
                    new { role = "user", content = userMessage.Trim() }
                }
            };

            using var response = await _http.PostAsJsonAsync("api/chat", payload, ct);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadFromJsonAsync<OllamaChatApiResponse>(JsonOptions, ct);
            var raw = StripThinkAndFences(body?.Message?.Content ?? string.Empty);
            if (string.IsNullOrWhiteSpace(raw)) return null;

            try
            {
                var parsed = JsonSerializer.Deserialize<SmalltalkReplyPayload>(raw, JsonOptions);
                return string.IsNullOrWhiteSpace(parsed?.Reply) ? null : parsed.Reply.Trim();
            }
            catch
            {
                return raw;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[CustomerSupport] Không sinh được câu trả lời smalltalk từ Ollama.");
            return null;
        }
    }

    private static string BuildSystemPrompt(
        DateTime localNow,
        IReadOnlyList<string> cinemaNames,
        IReadOnlyList<string> genreNames,
        ChatContext? prevContext,
        string[]? recentMovies)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Phan tich y dinh chatbot rap phim CineStar (chap nhan sai chinh ta/khong dau). Chi tra ve JSON dung schema.");
        sb.AppendLine($"Hom nay: {localNow:yyyy-MM-dd}. Ngay mai: {localNow.AddDays(1):yyyy-MM-dd}. Gio: {localNow:HH:mm}.");
        sb.AppendLine("intent: greeting|smalltalk|movies|movie_insights|movie_detail|showtimes|cinemas|fnb|vouchers|guide|my_bookings|unknown.");
        sb.AppendLine("- smalltalk: cau hoi ngoai le, tro chuyen doi thuong (vd: 'toi la ai', 'ban la ai', 'buon qua', 'ke chuyen vui', 'thoi tiet').");
        sb.AppendLine("- movie_insights: hoi phim hay/danh gia cao/tich cuc (insightType=top_rated|reviews), phim dang hot/ban chay (trending), phim gia dinh/tre em (family), phim ngan (short).");
        sb.AppendLine("- movie_detail: hoi chi tiet/noi dung/dao dien/dien vien/review cua 1 phim cu the.");
        sb.AppendLine("- followUp=true neu hoi noi tiep. CHI dien date/afterTime neu nguoi dung THUC SU nhac ngay/gio.");

        if (recentMovies is { Length: > 0 })
            sb.AppendLine("RecentMovies: " + string.Join(", ", recentMovies.Select((m, i) => $"{i + 1}.{m}")));
        if (cinemaNames.Count > 0)
            sb.AppendLine("Rap: " + string.Join(", ", cinemaNames));
        if (genreNames.Count > 0)
            sb.AppendLine("The loai: " + string.Join(", ", genreNames));
        if (prevContext is not null && !string.IsNullOrWhiteSpace(prevContext.Intent))
            sb.AppendLine($"Prev: intent={prevContext.Intent}, movie={prevContext.Movie ?? "null"}, cinema={prevContext.Cinema ?? "null"}, date={prevContext.Date ?? "null"}.");

        return sb.ToString();
    }

    private static ChatContext MergeContext(
        ChatContext parsed,
        ChatRequest request,
        DateTime localNow,
        IReadOnlyList<string> movieTitles,
        IReadOnlyList<string> cinemaNames,
        IReadOnlyList<string> genreNames)
    {
        var lower = NormalizeText(request.Message);
        var prev = request.Context;

        var intent = parsed.Intent.Trim().ToLowerInvariant();
        var movieStatus = parsed.MovieStatus;
        var insightType = parsed.InsightType;

        // Xử lý rõ câu hỏi danh tính / trò chuyện ngoài lề trước để không bao giờ bị nhầm sang lịch chiếu
        if (IsIdentityOrSmalltalk(lower) && FindFuzzyMatch(lower, movieTitles) is null)
        {
            return new ChatContext(Intent: "smalltalk", FollowUp: false);
        }

        // Khớp tên phim / rạp / thể loại có hỗ trợ sai chính tả & viết tắt
        var ordinalMovie = ResolveOrdinalMovie(lower, request.RecentMovies);
        var matchedMovie = ordinalMovie
            ?? (!string.IsNullOrWhiteSpace(parsed.Movie) ? FindFuzzyMatch(NormalizeText(parsed.Movie), movieTitles) ?? parsed.Movie.Trim() : null)
            ?? FindFuzzyMatch(lower, movieTitles);

        var matchedCinema = (!string.IsNullOrWhiteSpace(parsed.Cinema) ? FindFuzzyMatch(NormalizeText(parsed.Cinema), cinemaNames, stripCinemaPrefix: true) ?? parsed.Cinema.Trim() : null)
            ?? FindFuzzyMatch(lower, cinemaNames, stripCinemaPrefix: true);

        var matchedGenre = (!string.IsNullOrWhiteSpace(parsed.Genre) ? FindFuzzyMatch(NormalizeText(parsed.Genre), genreNames) ?? parsed.Genre.Trim() : null)
            ?? FindFuzzyMatch(lower, genreNames);

        // CHỈ chấp nhận date/afterTime khi người dùng thực sự nhắc ngày/giờ (tránh LLM tự bịa ngày hôm nay)
        var hasExplicitDateHint = HasDateHint(lower);
        var date = hasExplicitDateHint ? NormalizeDate(parsed.Date, lower, localNow) : null;

        var explicitAfterTime = ExtractAfterTime(lower);
        var hasTimeHint = Regex.IsMatch(lower, @"\b(sau|tu)\s+\d|\d{1,2}\s*(h|gio|:)|\btoi nay\b|\btoi mai\b|\bchieu nay\b|\bchieu mai\b|\bsang nay\b|\bsang mai\b");
        var afterTime = intent is "movies" or "movie_insights" or "movie_detail" or "smalltalk" or "unknown"
            ? null
            : (explicitAfterTime ?? (hasTimeHint ? NormalizeTime(parsed.AfterTime) : null));

        // Bắt các từ khóa insight sâu / chi tiết phim ngay cả khi gõ sai chính tả nhẹ
        var detectedInsight = DetectInsightType(lower);
        if (detectedInsight is not null && !hasExplicitDateHint && afterTime is null && matchedMovie is null)
        {
            intent = "movie_insights";
            insightType = detectedInsight;
        }
        else if (matchedMovie is not null && IsMovieDetailQuestion(lower) && !hasExplicitDateHint && afterTime is null)
        {
            intent = "movie_detail";
        }

        if (parsed.FollowUp && prev is not null && intent != "smalltalk")
        {
            if (intent == "unknown" && !string.IsNullOrWhiteSpace(prev.Intent) && prev.Intent != "smalltalk")
                intent = prev.Intent;

            if (matchedMovie is null && string.IsNullOrWhiteSpace(matchedGenre))
                matchedMovie = prev.Movie;

            matchedCinema ??= prev.Cinema;
            date ??= prev.Date;
            afterTime ??= prev.AfterTime;
            movieStatus ??= prev.MovieStatus;

            if ((intent == "movies" || intent == "movie_insights" || intent == "movie_detail" || intent == "unknown")
                && (date is not null || afterTime is not null || matchedCinema is not null))
            {
                intent = "showtimes";
            }
        }

        // Nếu người dùng hỏi đích danh 1 phim (kể cả gõ sai chính tả) mà intent đang là unknown
        if (intent == "unknown" && matchedMovie is not null)
        {
            intent = (date is not null || afterTime is not null || matchedCinema is not null) ? "showtimes" : "movie_detail";
        }
        else if (intent == "unknown" && (hasExplicitDateHint || afterTime is not null))
        {
            intent = "showtimes";
        }
        else if (intent == "unknown" && matchedGenre is not null)
        {
            intent = "movies";
        }

        if (intent == "movies")
        {
            if (lower.Contains("sap chieu") || lower.Contains("sap ra"))
                movieStatus = "ComingSoon";
            else if (lower.Contains("dang chieu") || movieStatus is null)
                movieStatus = "NowShowing";
        }

        if (intent == "movie_insights" && string.IsNullOrWhiteSpace(insightType))
        {
            insightType = detectedInsight ?? "top_rated";
        }

        return new ChatContext(
            Intent: intent,
            FollowUp: parsed.FollowUp,
            Movie: matchedMovie,
            Genre: matchedGenre,
            Cinema: matchedCinema,
            Date: date,
            AfterTime: afterTime,
            MovieStatus: movieStatus,
            InsightType: insightType);
    }

    private static ChatContext HeuristicExtract(
        ChatRequest request,
        DateTime localNow,
        IReadOnlyList<string> movieTitles,
        IReadOnlyList<string> cinemaNames,
        IReadOnlyList<string> genreNames)
    {
        var lower = NormalizeText(request.Message);
        var prev = request.Context;

        var movie = ResolveOrdinalMovie(lower, request.RecentMovies) ?? FindFuzzyMatch(lower, movieTitles);
        var cinema = FindFuzzyMatch(lower, cinemaNames, stripCinemaPrefix: true);
        var genre = FindFuzzyMatch(lower, genreNames);
        var date = HasDateHint(lower) ? NormalizeDate(null, lower, localNow) : null;
        var afterTime = ExtractAfterTime(lower);
        var insightType = DetectInsightType(lower);

        bool hasFollowUpWords = lower.Contains("thi sao") || lower.Contains("con ") || lower.Contains("phim thu")
            || lower.Contains("phim do") || lower.Contains("phim nay") || lower.Contains("suat nao")
            || lower.Contains("o rap") || (afterTime is not null && movie is null && genre is null);

        string intent = "smalltalk";
        string? movieStatus = null;

        if (Regex.IsMatch(lower, @"\b(xin chao|chao|hello|hi|hey|cam on|thanks)\b") && movie is null && date is null && afterTime is null)
        {
            intent = "greeting";
        }
        else if (IsIdentityOrSmalltalk(lower) && movie is null)
        {
            intent = "smalltalk";
        }
        else if (Regex.IsMatch(lower, @"(combo|bap|nuoc|bap nc|do an|thuc uong|popcorn|fnb|snack)"))
        {
            intent = "fnb";
        }
        else if (Regex.IsMatch(lower, @"(voucher|vocher|ma giam|giam gia|giam gja|khuyen mai|uu dai|promo|code)"))
        {
            intent = "vouchers";
        }
        else if (Regex.IsMatch(lower, @"(ve da mua|ve cua toi|don hang cua toi|lich su dat ve|don cua toi|booking cua toi)"))
        {
            intent = lower.Contains("o dau") ? "guide" : "my_bookings";
        }
        else if (Regex.IsMatch(lower, @"(huong dan|cach dat|dat ve nhu|thanh toan|vietqr|giu ghe|hoan ve|huy ve|doi ve|chinh sach|quy dinh)"))
        {
            intent = "guide";
        }
        else if (insightType is not null && movie is null && date is null && afterTime is null)
        {
            intent = "movie_insights";
        }
        else if (movie is not null && IsMovieDetailQuestion(lower) && date is null && afterTime is null)
        {
            intent = "movie_detail";
        }
        else if (Regex.IsMatch(lower, @"(chi nhanh|dia chi|hotline|lien he|cum rap)") && date is null && afterTime is null && movie is null)
        {
            intent = "cinemas";
        }
        else if (Regex.IsMatch(lower, @"(suat chieu|suat chiu|lich chieu|lic chiu|gio chieu|suat nao|gia ve|chieu luc|toi nay|toi mai|ngay mai|hom nay)") || afterTime is not null)
        {
            intent = "showtimes";
        }
        else if (movie is not null)
        {
            intent = date is not null || cinema is not null ? "showtimes" : "movie_detail";
        }
        else if (Regex.IsMatch(lower, @"(phim|goi y|dang chieu|sap chieu)") || genre is not null)
        {
            intent = "movies";
            if (lower.Contains("sap chieu"))
                movieStatus = "ComingSoon";
            else
                movieStatus = "NowShowing";
        }

        if (hasFollowUpWords && prev is not null && intent is "smalltalk" or "unknown" or "movies")
        {
            movie ??= string.IsNullOrWhiteSpace(genre) ? prev.Movie : null;
            cinema ??= prev.Cinema;
            date ??= prev.Date;
            afterTime ??= prev.AfterTime;
            if (date is not null || afterTime is not null || movie is not null)
                intent = "showtimes";
        }

        return new ChatContext(
            Intent: intent,
            FollowUp: hasFollowUpWords,
            Movie: movie,
            Genre: genre,
            Cinema: cinema,
            Date: date,
            AfterTime: afterTime,
            MovieStatus: movieStatus,
            InsightType: insightType);
    }

    private static bool IsIdentityOrSmalltalk(string lower)
    {
        return Regex.IsMatch(lower,
            @"(^|\b)(toi la ai|minh la ai|ban la ai|may la ai|ten ban la gi|ban ten gi|hom nay troi|thoi tiet|ke chuyen|chuyen cuoi|tam su|buon qua|chan qua|an gi|uong gi|may gio roi|ban co khoe|khoe khong|ai tao ra ban)(\b|$)");
    }

    private static bool IsMovieDetailQuestion(string lower)
    {
        return Regex.IsMatch(lower,
            @"(noi ve gi|tom tat|cot truyen|dao dien|dien vien|review|danh gia|co hay khong|hay khong|bao nhieu phut|thoi luong|do tuoi|gioi han tuoi|thong tin|chi tiet|phan loai)");
    }

    private static string? DetectInsightType(string lower)
    {
        if (Regex.IsMatch(lower, @"(danh gia tich cuc|danh gia cao|diem cao|review tot|khen nhieu|hay nhat|top phim|phim hay|dang xem|xuat sac)"))
            return "top_rated";

        if (Regex.IsMatch(lower, @"(dang hot|hot nhat|ban chay|nhieu nguoi xem|dong khach|noi bat|trending|thinh hanh|pho bien)"))
            return "trending";

        if (Regex.IsMatch(lower, @"(review|nhan xet|binh luan|khach noi gi|khan gia noi gi)"))
            return "reviews";

        if (Regex.IsMatch(lower, @"(tre em|gia dinh|con nit|be di xem|nha co be|thieu nhi|moi lua tuoi)"))
            return "family";

        if (Regex.IsMatch(lower, @"(phim ngan|it thoi gian|duoi 2 tieng|khong dai)"))
            return "short";

        return null;
    }

    private static bool HasDateHint(string lower)
    {
        return lower.Contains("hom nay")
            || lower.Contains("toi nay")
            || lower.Contains("chieu nay")
            || lower.Contains("sang nay")
            || lower.Contains("ngay mai")
            || lower.Contains("toi mai")
            || lower.Contains("chieu mai")
            || lower.Contains("sang mai")
            || lower.Contains("ngay kia")
            || lower.Contains("ngay mot")
            || Regex.IsMatch(lower, @"\bmai\b")
            || Regex.IsMatch(lower, @"\b\d{1,2}[\/\-]\d{1,2}(?:[\/\-]\d{2,4})?\b")
            || Regex.IsMatch(lower, @"\b20\d{2}-\d{2}-\d{2}\b");
    }

    private static string? ResolveOrdinalMovie(string normalizedLower, string[]? recentMovies)
    {
        if (recentMovies is not { Length: > 0 })
            return null;

        var m = Regex.Match(normalizedLower, @"phim\s+(?:thu\s+)?(\d+|nhat|dau(?:\s+tien)?|hai|ba|bon|tu|nam)");
        if (!m.Success)
            return null;

        var token = m.Groups[1].Value;
        int idx = token switch
        {
            "nhat" or "dau" or "dau tien" or "1" => 0,
            "hai" or "2" => 1,
            "ba" or "3" => 2,
            "bon" or "tu" or "4" => 3,
            "nam" or "5" => 4,
            _ when int.TryParse(token, out var n) => n - 1,
            _ => -1
        };

        return idx >= 0 && idx < recentMovies.Length ? recentMovies[idx] : null;
    }

    private static string? NormalizeDate(string? rawDate, string normalizedLower, DateTime localNow)
    {
        if (normalizedLower.Contains("ngay mai") || normalizedLower.Contains("toi mai") || normalizedLower.Contains("chieu mai") || normalizedLower.Contains("sang mai") || Regex.IsMatch(normalizedLower, @"\bmai\b"))
            return localNow.AddDays(1).ToString("yyyy-MM-dd");

        if (normalizedLower.Contains("hom nay") || normalizedLower.Contains("toi nay") || normalizedLower.Contains("chieu nay") || normalizedLower.Contains("sang nay"))
            return localNow.ToString("yyyy-MM-dd");

        if (normalizedLower.Contains("ngay kia") || normalizedLower.Contains("ngay mot"))
            return localNow.AddDays(2).ToString("yyyy-MM-dd");

        if (!string.IsNullOrWhiteSpace(rawDate) &&
            DateTime.TryParseExact(rawDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd");
        }

        var dm = Regex.Match(normalizedLower, @"\b(\d{1,2})[\/\-](\d{1,2})(?:[\/\-](\d{4}))?\b");
        if (dm.Success &&
            int.TryParse(dm.Groups[1].Value, out var day) &&
            int.TryParse(dm.Groups[2].Value, out var month))
        {
            int year = dm.Groups[3].Success && int.TryParse(dm.Groups[3].Value, out var y) ? y : localNow.Year;
            if (month is >= 1 and <= 12 && day is >= 1 and <= 31)
            {
                try { return new DateTime(year, month, day).ToString("yyyy-MM-dd"); }
                catch { }
            }
        }

        return null;
    }

    private static string? NormalizeTime(string? rawTime)
    {
        if (string.IsNullOrWhiteSpace(rawTime))
            return null;

        var m = Regex.Match(rawTime.Trim(), @"^(\d{1,2}):(\d{2})$");
        if (!m.Success)
            return null;

        if (int.TryParse(m.Groups[1].Value, out var h) && int.TryParse(m.Groups[2].Value, out var min) && h is >= 0 and <= 23 && min is >= 0 and <= 59)
            return $"{h:D2}:{min:D2}";

        return null;
    }

    private static string? ExtractAfterTime(string normalizedLower)
    {
        var m = Regex.Match(normalizedLower, @"(?:sau|tu)\s*(\d{1,2})\s*(?:h|gio|:)?\s*(\d{0,2})\s*(toi|chieu|sang)?");
        if (!m.Success)
            return null;

        if (!int.TryParse(m.Groups[1].Value, out var hour) || hour < 0 || hour > 23)
            return null;

        int minute = 0;
        if (!string.IsNullOrEmpty(m.Groups[2].Value) && int.TryParse(m.Groups[2].Value, out var minVal) && minVal is >= 0 and <= 59)
            minute = minVal;

        var period = m.Groups[3].Value;
        if ((period == "toi" || period == "chieu") && hour < 12)
            hour += 12;

        return $"{hour:D2}:{minute:D2}";
    }

    /// <summary>
    /// Tìm khớp chuỗi mờ (hỗ trợ sai chính tả, thiếu dấu, gõ tắt: vd "avnger", "doramon", "kin di", "quoc than").
    /// </summary>
    public static string? FindFuzzyMatch(string normalizedInput, IReadOnlyList<string> candidates, bool stripCinemaPrefix = false)
    {
        if (string.IsNullOrWhiteSpace(normalizedInput) || candidates.Count == 0)
            return null;

        // 1. Exact substring match (ưu tiên khớp dài nhất)
        string? bestExact = null;
        int bestExactLen = 0;
        foreach (var item in candidates)
        {
            var norm = NormalizeText(item);
            if (norm.Length < 3) continue;

            if (Regex.IsMatch(normalizedInput, $@"\b{Regex.Escape(norm)}\b"))
            {
                if (norm.Length > bestExactLen)
                {
                    bestExactLen = norm.Length;
                    bestExact = item;
                }
                continue;
            }

            if (stripCinemaPrefix)
            {
                var stripped = norm.Replace("cinestar", "").Replace("(sinh vien)", "").Trim();
                if (stripped.Length >= 4 && normalizedInput.Contains(stripped, StringComparison.Ordinal))
                {
                    if (stripped.Length > bestExactLen)
                    {
                        bestExactLen = stripped.Length;
                        bestExact = item;
                    }
                }
            }
        }
        if (bestExact is not null)
            return bestExact;

        // 2. Fuzzy word / n-gram match với Levenshtein distance
        var inputWords = Tokenize(normalizedInput);
        if (inputWords.Length == 0)
            return null;

        string? bestFuzzy = null;
        double bestScore = 0.0;

        foreach (var item in candidates)
        {
            var norm = NormalizeText(item);
            if (stripCinemaPrefix)
                norm = norm.Replace("cinestar", "").Replace("(sinh vien)", "").Trim();

            var candWords = Tokenize(norm).Where(w => w.Length >= 2 && w is not ("the" or "and" or "part" or "va" or "cua" or "mot")).ToArray();
            if (candWords.Length == 0) continue;

            // So khớp từng từ đặc trưng dài >= 5 ký tự (ví dụ: "avengers", "oppenheimer", "doraemon", "spider", "deadpool")
            double score = 0;
            int matchedWords = 0;
            foreach (var cw in candWords)
            {
                double bestWordSim = 0;
                foreach (var iw in inputWords)
                {
                    if (iw.Length < 3) continue;
                    // Không so khớp từ phổ thông tiếng Việt với tên phim ngắn ("mai" vs "ngay mai" đã loại bằng điều kiện độ dài/ngữ cảnh)
                    if (cw == "mai" && (normalizedInput.Contains("ngay mai") || normalizedInput.Contains("toi mai") || normalizedInput.Contains("khuyen mai")))
                        continue;

                    double sim = Similarity(iw, cw);
                    if (sim > bestWordSim)
                        bestWordSim = sim;
                }

                // Ngưỡng chặt cho từ ngắn, nới nhẹ cho từ dài >= 6 ký tự (chống sai 1-2 ký tự)
                double threshold = cw.Length >= 7 ? 0.68 : (cw.Length >= 5 ? 0.75 : 0.88);
                if (bestWordSim >= threshold)
                {
                    matchedWords++;
                    score += bestWordSim * (cw.Length >= 6 ? 1.4 : 1.0);
                }
            }

            // Hoặc khớp nguyên cụm từ liền nhau không dấu (vd: "spiderman" vs "spider man", "kin di" vs "kinh di")
            var compactCand = string.Concat(candWords);
            if (compactCand.Length >= 5)
            {
                for (int i = 0; i < inputWords.Length; i++)
                {
                    var singleSim = Similarity(inputWords[i], compactCand);
                    if (singleSim >= 0.76 && singleSim * 1.6 > score)
                    {
                        score = singleSim * 1.6;
                        matchedWords = Math.Max(matchedWords, 1);
                    }
                    if (i + 1 < inputWords.Length)
                    {
                        var pair = inputWords[i] + inputWords[i + 1];
                        var pairSim = Similarity(pair, compactCand);
                        if (pairSim >= 0.78 && pairSim * 1.8 > score)
                        {
                            score = pairSim * 1.8;
                            matchedWords = Math.Max(matchedWords, 2);
                        }
                    }
                }
            }

            bool qualifies = (candWords.Length == 1 && matchedWords >= 1 && score >= 0.80)
                || (candWords.Length >= 2 && (matchedWords >= 2 || (matchedWords == 1 && candWords.Any(w => w.Length >= 6) && score >= 0.95)));

            if (qualifies && score > bestScore)
            {
                bestScore = score;
                bestFuzzy = item;
            }
        }

        return bestFuzzy;
    }

    private static string[] Tokenize(string text)
    {
        return Regex.Split(text, @"[^a-z0-9]+")
            .Where(t => t.Length > 0)
            .ToArray();
    }

    private static double Similarity(string a, string b)
    {
        if (a == b) return 1.0;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 1.0;
        int dist = LevenshteinDistance(a, b);
        return 1.0 - ((double)dist / maxLen);
    }

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length, m = t.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }

    private static string StripThinkAndFences(string text)
    {
        text = Regex.Replace(text, @"<think>[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase).Trim();
        if (text.StartsWith("```"))
        {
            text = Regex.Replace(text, @"^```(?:json)?\s*", string.Empty, RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\s*```$", string.Empty);
        }
        return text.Trim();
    }

    public static string NormalizeText(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var normalized = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat != UnicodeCategory.NonSpacingMark)
                sb.Append(c == 'đ' ? 'd' : c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private sealed class OllamaChatApiResponse
    {
        public OllamaMessage? Message { get; set; }
    }

    private sealed class OllamaMessage
    {
        public string? Role { get; set; }
        public string? Content { get; set; }
    }

    private sealed class SmalltalkReplyPayload
    {
        public string? Reply { get; set; }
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

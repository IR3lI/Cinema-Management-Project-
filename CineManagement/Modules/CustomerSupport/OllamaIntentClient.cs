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

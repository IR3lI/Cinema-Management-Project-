using CineManagement.Data;
using CineManagement.Modules.Catalog.Domain;
using CineManagement.Modules.Cinemas.Domain;
using Xunit;

namespace CineManagement.Tests;

public class NowShowingShowtimeGeneratorTests
{
    private static List<ScreeningRoom> CreateSampleRooms() =>
    [
        new ScreeningRoom { RoomId = 1, RoomName = "Phòng 1 - Standard", RoomType = RoomType.Standard, IsActive = true },
        new ScreeningRoom { RoomId = 2, RoomName = "Phòng 2 - VIP Gold", RoomType = RoomType.VIP, IsActive = true },
        new ScreeningRoom { RoomId = 3, RoomName = "Phòng 3 - IMAX Laser", RoomType = RoomType.IMAX, IsActive = true }
    ];

    [Fact]
    public void BuildUpcomingShowtimesForNowShowingMovies_GeneratesForAllNowShowingMoviesEvenWhenManyExistForOtherMovies()
    {
        var now = new DateTime(2026, 12, 7, 8, 0, 0);
        const int minPerMovie = 8;

        var movies = new List<Movie>
        {
            new() { MovieId = 1, Title = "Phim Đang Chiếu 1", Duration = 120, Status = MovieStatus.NowShowing, IsActive = true, Format = "2D", SubtitleType = "Phụ đề Việt" },
            new() { MovieId = 2, Title = "Phim Đang Chiếu 2", Duration = 110, Status = MovieStatus.NowShowing, IsActive = true, Format = "2D", SubtitleType = "Lồng tiếng Việt" },
            new() { MovieId = 3, Title = "Phim Sắp Chiếu", Duration = 115, Status = MovieStatus.ComingSoon, IsActive = true, Format = "2D", SubtitleType = "Phụ đề Việt" },
            new() { MovieId = 4, Title = "Phim Ẩn", Duration = 100, Status = MovieStatus.NowShowing, IsActive = false, Format = "2D", SubtitleType = "Phụ đề Việt" }
        };

        var rooms = CreateSampleRooms();

        // 50 suất chiếu sẵn có cho Movie 1 (vượt ngưỡng cũ 40)
        var existing = new List<Showtime>();
        for (int i = 0; i < 50; i++)
        {
            var start = now.Date.AddDays(i % 5).AddHours(9 + (i / 5));
            existing.Add(new Showtime
            {
                ShowtimeId = i + 1,
                MovieId = 1,
                RoomId = rooms[i % 2].RoomId, // phòng 1 & 2, để trống phòng 3 hoặc các khung giờ khác
                StartTime = start,
                EndTime = start.AddMinutes(135),
                TicketPrice = 90000m,
                Status = ShowtimeStatus.Available
            });
        }

        var generated = SeedData.BuildUpcomingShowtimesForNowShowingMovies(
            movies,
            rooms,
            existing,
            now,
            daysAhead: 7,
            minUpcomingPerMovie: minPerMovie);

        var movie2Showtimes = generated.Where(s => s.MovieId == 2).ToList();
        Assert.True(movie2Showtimes.Count >= minPerMovie, $"Expected Movie 2 to have >= {minPerMovie} showtimes, got {movie2Showtimes.Count}");
        Assert.All(movie2Showtimes, s =>
        {
            Assert.Equal(ShowtimeStatus.Available, s.Status);
            Assert.True(s.StartTime >= now.AddMinutes(15));
        });

        Assert.DoesNotContain(generated, s => s.MovieId == 1);
        Assert.DoesNotContain(generated, s => s.MovieId == 3);
        Assert.DoesNotContain(generated, s => s.MovieId == 4);
    }

    [Fact]
    public void BuildUpcomingShowtimesForNowShowingMovies_NeverCreatesOverlappingShowtimesInSameRoom()
    {
        var now = new DateTime(2026, 12, 7, 8, 0, 0);

        var movies = new List<Movie>
        {
            new() { MovieId = 10, Title = "Phim Dài 170 Phút", Duration = 170, Status = MovieStatus.NowShowing, IsActive = true, Format = "IMAX 2D", SubtitleType = "Phụ đề Việt" },
            new() { MovieId = 11, Title = "Phim Thứ Hai", Duration = 120, Status = MovieStatus.NowShowing, IsActive = true, Format = "2D", SubtitleType = "Phụ đề Việt" }
        };

        var rooms = new List<ScreeningRoom>
        {
            new() { RoomId = 1, RoomName = "Phòng 1 - Standard", RoomType = RoomType.Standard, IsActive = true }
        };

        // Suất có sẵn lúc 11:00 -> 13:45 tại Room 1 (cần chặn cả slot 11:30 và 13:30)
        var existing = new List<Showtime>
        {
            new()
            {
                ShowtimeId = 1,
                MovieId = 10,
                RoomId = 1,
                StartTime = new DateTime(2026, 12, 7, 11, 0, 0),
                EndTime = new DateTime(2026, 12, 7, 13, 45, 0),
                TicketPrice = 90000m,
                Status = ShowtimeStatus.Available
            }
        };

        var generated = SeedData.BuildUpcomingShowtimesForNowShowingMovies(
            movies,
            rooms,
            existing,
            now,
            daysAhead: 7,
            minUpcomingPerMovie: 8);

        Assert.NotEmpty(generated);

        var allRoom1 = existing.Concat(generated)
            .Where(s => s.RoomId == 1 && s.Status != ShowtimeStatus.Canceled)
            .OrderBy(s => s.StartTime)
            .ToList();

        for (int i = 0; i < allRoom1.Count - 1; i++)
        {
            var currentEnd = allRoom1[i].EndTime ?? allRoom1[i].StartTime.AddMinutes(135);
            var nextStart = allRoom1[i + 1].StartTime;
            Assert.True(currentEnd <= nextStart,
                $"Showtime overlap detected in Room 1: [{allRoom1[i].StartTime} - {currentEnd}] vs [{nextStart} - {allRoom1[i + 1].EndTime}]");
        }
    }

    [Fact]
    public void BuildUpcomingShowtimesForNowShowingMovies_IsIdempotentWhenMinimumMet()
    {
        var now = new DateTime(2026, 12, 7, 8, 0, 0);

        var movies = new List<Movie>
        {
            new() { MovieId = 1, Title = "Phim A", Duration = 110, Status = MovieStatus.NowShowing, IsActive = true },
            new() { MovieId = 2, Title = "Phim B", Duration = 125, Status = MovieStatus.NowShowing, IsActive = true }
        };

        var rooms = CreateSampleRooms();

        var firstPass = SeedData.BuildUpcomingShowtimesForNowShowingMovies(
            movies,
            rooms,
            new List<Showtime>(),
            now,
            daysAhead: 7,
            minUpcomingPerMovie: 8);

        Assert.Equal(8, firstPass.Count(s => s.MovieId == 1));
        Assert.Equal(8, firstPass.Count(s => s.MovieId == 2));

        var secondPass = SeedData.BuildUpcomingShowtimesForNowShowingMovies(
            movies,
            rooms,
            firstPass,
            now,
            daysAhead: 7,
            minUpcomingPerMovie: 8);

        Assert.Empty(secondPass);
    }
}

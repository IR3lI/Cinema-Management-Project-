-- NFR-PERF-04 Verification Script: Composite Index Usage & Execution Time <= 20 ms (MariaDB 10.11+)
-- Chạy trong MariaDB client: SOURCE scripts/verify-composite-indexes.sql;

-- 1. Kiểm tra danh sách Composite Indexes đã tạo
SHOW INDEX FROM showtimeseats;
SHOW INDEX FROM bookings;
SHOW INDEX FROM showtimes;
SHOW INDEX FROM outboxmessages;

-- 2. Kiểm tra Execution Plan (EXPLAIN) cho các truy vấn nóng
-- 2a. Tra cứu sơ đồ ghế theo suất chiếu (sử dụng IX_showtimeseats_ShowtimeId_SeatId / IX_showtimeseats_ShowtimeId_Status_HeldByUserId)
EXPLAIN SELECT ShowtimeSeatId, SeatId, Status, HeldByUserId, HoldExpiresAt, Version
FROM showtimeseats
WHERE ShowtimeId = 1 AND Status = 1;

-- 2b. Worker quét ghế quá hạn giữ chỗ (sử dụng IX_showtimeseats_Status_HoldExpiresAt)
EXPLAIN SELECT ShowtimeSeatId, ShowtimeId, SeatId, HoldExpiresAt, Version
FROM showtimeseats
WHERE Status = 1 AND HoldExpiresAt <= UTC_TIMESTAMP();

-- 2c. Tra cứu mã đơn tại quầy POS & kiểm tra trạng thái đơn (sử dụng IX_bookings_BookingCode / IX_bookings_BookingCode_Status)
EXPLAIN SELECT BookingId, BookingCode, Status, PaymentStatus, FinalAmount
FROM bookings
WHERE BookingCode = 'BK2611190001' AND Status = 1;

-- 2d. Tra cứu lịch sử đặt vé theo UserId (sử dụng IX_bookings_UserId_BookingTime)
EXPLAIN SELECT BookingId, BookingCode, ShowtimeId, Status, FinalAmount
FROM bookings
WHERE UserId = 'sample-user-id'
ORDER BY BookingTime DESC
LIMIT 20;

-- 2e. Quét đơn Pending quá hạn (sử dụng IX_bookings_Status_BookingTime)
EXPLAIN SELECT BookingId, Status, BookingTime
FROM bookings
WHERE Status = 0 AND BookingTime <= DATE_SUB(UTC_TIMESTAMP(), INTERVAL 5 MINUTE);

-- 2f. Tra cứu suất chiếu đang mở theo phim (sử dụng IX_showtimes_MovieId_Status_StartTime)
EXPLAIN SELECT ShowtimeId, RoomId, StartTime, TicketPrice
FROM showtimes
WHERE MovieId = 1 AND Status = 0 AND StartTime >= UTC_TIMESTAMP()
ORDER BY StartTime;

-- 2g. Worker quét hàng đợi Outbox với Exponential Backoff (sử dụng IX_outboxmessages_ProcessedAt_RetryCount_NextAttemptAt)
EXPLAIN SELECT Id, Type, Payload, RetryCount, NextAttemptAt
FROM outboxmessages
WHERE ProcessedAt IS NULL AND RetryCount < MaxRetries AND (NextAttemptAt IS NULL OR NextAttemptAt <= UTC_TIMESTAMP())
ORDER BY CreatedAt
LIMIT 10;

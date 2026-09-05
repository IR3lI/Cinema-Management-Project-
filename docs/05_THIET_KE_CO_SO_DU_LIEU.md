# TÀI LIỆU THIẾT KẾ CƠ SỞ DỮ LIỆU & SƠ ĐỒ THỰC THỂ (3NF ERD)
## HỆ THỐNG QUẢN LÝ CHUỖI RẠP CHIẾU PHIM TẬP TRUNG (CINEMANAGEMENT)

> **Hệ quản trị CSDL**: MariaDB 10.11 / MySQL 8.0 (Storage Engine: InnoDB, Charset: utf8mb4)  
> **Tên Database**: `cinema_db` (Port: 3306)  
> **Tiêu chuẩn chuẩn hóa**: Chuẩn hóa Dạng chuẩn 3 (Third Normal Form - 3NF)  
> **Chiến lược tương tranh**: Khóa phiên bản [ConcurrencyCheck] Version Token + IsolationLevel.Serializable

---

## 1. CHIẾN LƯỢC THIẾT KẾ CSDL CHUẨN HÓA 3NF

Cơ sở dữ liệu của **CineManagement** được thiết kế đáp ứng các nguyên tắc chuẩn hóa 3NF nghiêm ngặt nhằm tránh dư thừa dữ liệu và tối ưu hiệu năng:
1. **Tách biệt Trạng thái Ghế Vật lý và Trạng thái Suất chiếu**:
   * Bảng `seats`: Đại diện cho vị trí phần cứng cố định của phòng chiếu (`GridRow`, `GridCol`, `SeatTypeId`, `IsActive`).
   * Bảng `showtimeseats`: Đại diện cho trạng thái động biến thiên theo từng suất chiếu cụ thể (`Status`: Available, Held, Reserved; `HeldByUserId`, `HoldExpiresAt`, `Version`). Một ghế vật lý có thể tham gia hàng ngàn suất chiếu khác nhau mà không bao giờ gây xung đột dữ liệu.
2. **Snapshot Đơn Giá và Thông Tin Vé**:
   * Bảng `tickets` và `bookingconcessions` lưu trữ snapshot đơn giá (`Price`, `UnitPrice`) tại thời điểm khách hàng thanh toán thành công. Khi quản trị viên thay đổi giá vé hoặc giá bắp nước trong tương lai, lịch sử doanh thu quá khứ không bao giờ bị sai lệch.
3. **Mở rộng Chuỗi Cụm Rạp (Multiplex Cinema Chain)**:
   * Bảng `cinemas` liên kết 1-N với `screeningrooms`, cho phép quản lý chuỗi hàng chục cụm rạp trên toàn quốc (`CS-QT`, `CS-HBT`, `CS-BD`).
4. **Đảm bảo Tính Toàn Vẹn với Transactional Outbox Pattern**:
   * Bảng `outboxmessages` lưu vết các thông điệp sự kiện (`TicketEmail`) trong cùng một Local Transaction với đơn hàng, bảo đảm tính nguyên tử $ACID$.

---

## 2. SƠ ĐỒ QUAN HỆ THỰC THỂ TỔNG THỂ (MERMAID ERD 15 BẢNG CHUẨN 3NF)

> **File thiết kế Draw.io gốc**: [`erd_cinemanagement.drawio`](./erd_cinemanagement.drawio) *(Mở trực tiếp trên Draw.io hoặc [app.diagrams.net](https://app.diagrams.net))*

```mermaid
erDiagram
    roles ||--o{ users : "phân quyền (1-N)"
    cinemas ||--o{ screeningrooms : "sở hữu (1-N)"
    screeningrooms ||--o{ showtimes : "tổ chức tại (1-N)"
    screeningrooms ||--o{ seats : "chứa (1-N)"
    seattypes ||--o{ seats : "phân loại (1-N)"
    movies ||--o{ showtimes : "lập lịch (1-N)"
    showtimes ||--o{ showtimeseats : "sinh trạng thái ghế (1-N)"
    seats ||--o{ showtimeseats : "ánh xạ vật lý (1-N)"
    showtimeseats ||--o| tickets : "khóa vé (1-1)"
    users ||--o{ bookings : "đặt hàng (1-N)"
    users ||--o{ bookings : "in bởi nhân viên (0-1)"
    showtimes ||--o{ bookings : "thuộc suất (1-N)"
    bookings ||--o{ tickets : "xuất vé (1-N)"
    fooditems ||--o{ bookingconcessions : "định nghĩa món (1-N)"
    bookings ||--o{ bookingconcessions : "chứa F&B (1-N)"
    bookings ||--o{ payments : "thanh toán (1-N)"

    outboxmessages {
        guid Id PK
        string Type
        string Payload
        datetime CreatedAt
        datetime ProcessedAt
        int RetryCount
        int MaxRetries
        string LastError
    }

    roles {
        string Id PK
        string Name
        string NormalizedName
    }

    users {
        string Id PK
        string UserName
        string Email
        string PhoneNumber
        string FullName
        string RoleName
        bool EmailConfirmed
        bool IsActive
        datetime CreatedAt
    }

    cinemas {
        int CinemaId PK
        string Code UK
        string Name
        string Address
        string City
        string Hotline
        string Email
        bool IsActive
        datetime CreatedAt
    }

    screeningrooms {
        int RoomId PK
        int CinemaId FK
        string RoomName
        int RoomType
        int Capacity
        int TotalRows
        int TotalCols
        bool IsActive
    }

    seattypes {
        int SeatTypeId PK
        string Code UK
        string Name
        decimal Surcharge
        int ColSpan
        string ColorCode
        bool IsActive
    }

    seats {
        int SeatId PK
        int RoomId FK
        int SeatTypeId FK
        string RowLabel
        int SeatNumber
        int GridRow
        int GridCol
        bool IsActive
    }

    movies {
        int MovieId PK
        string Title
        string Director
        string Cast
        int DurationMinutes
        string AgeRating
        string Country
        string Format
        string SubtitleType
        date ReleaseDate
        date EndDate
        bool IsActive
    }

    showtimes {
        int ShowtimeId PK
        int MovieId FK
        int RoomId FK
        datetime StartTime
        datetime EndTime
        decimal TicketPrice
        int Status
    }

    showtimeseats {
        int ShowtimeSeatId PK
        int ShowtimeId FK
        int SeatId FK
        int Status
        string HeldByUserId FK
        datetime HoldExpiresAt
        int Version
    }

    fooditems {
        int FoodItemId PK
        string Name
        int Category
        decimal Price
        string Description
        bool IsAvailable
    }

    bookings {
        int BookingId PK
        string BookingCode UK
        string UserId FK
        int ShowtimeId FK
        decimal TotalAmount
        decimal TicketAmount
        decimal FnBAmount
        decimal DiscountAmount
        decimal FinalAmount
        int Status
        string PaymentReference
        string ContactEmail
        string ContactPhone
        datetime CreatedAt
        datetime UpdatedAt
    }

    bookingconcessions {
        int BookingConcessionId PK
        int BookingId FK
        int FoodItemId FK
        int Quantity
        decimal UnitPrice
        string ItemName
    }

    payments {
        int PaymentId PK
        int BookingId FK
        decimal Amount
        int Method
        int Provider
        string TransactionCode UK
        int Status
        datetime PaidAt
        datetime CreatedAt
    }

    tickets {
        int TicketId PK
        int BookingId FK
        int ShowtimeId FK
        int SeatId FK
        int ShowtimeSeatId FK
        string TicketCode UK
        string SeatCode
        decimal UnitPrice
        int Status
        string QrPayload
        bool IsPrinted
        datetime PrintedAt
        string PrintedByUserId FK
        string ThermalReceiptCode
    }
```

---

## 3. TỪ ĐIỂN DỮ LIỆU CHI TIẾT (DATA DICTIONARY)

### 3.1. Bảng `cinemas` (Cụm rạp chi nhánh)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `CinemaId` | `INT` | PK, Auto Increment | Định danh duy nhất cụm rạp |
| `Code` | `VARCHAR(30)` | UNIQUE, NOT NULL | Mã định danh rạp (`CS-QT`, `CS-HBT`, `CS-BD`) |
| `Name` | `VARCHAR(150)` | NOT NULL | Tên thương mại cụm rạp |
| `Address` | `VARCHAR(300)` | NOT NULL | Địa chỉ chi tiết rạp chiếu |
| `City` | `VARCHAR(100)` | NOT NULL | Tỉnh / Thành phố trực thuộc |
| `Hotline` | `VARCHAR(30)` | NULL | Số điện thoại đường dây nóng |
| `Email` | `VARCHAR(150)` | NULL | Email liên hệ hỗ trợ |
| `IsActive` | `TINYINT(1)` | NOT NULL, DEFAULT 1 | Trạng thái rạp đang mở cửa |

### 3.2. Bảng `screeningrooms` (Phòng chiếu phim)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `RoomId` | `INT` | PK, Auto Increment | Định danh duy nhất phòng chiếu |
| `CinemaId` | `INT` | FK -> cinemas(CinemaId) | Thuộc cụm rạp nào |
| `RoomName` | `VARCHAR(100)` | NOT NULL | Tên phòng (`Phòng 1 - Standard`, `IMAX Laser`) |
| `TotalRows` | `INT` | NOT NULL | Số hàng trên lưới ma trận phòng |
| `TotalCols` | `INT` | NOT NULL | Số cột trên lưới ma trận phòng |
| `Capacity` | `INT` | NOT NULL | Tổng sức chứa ghế thực tế của phòng |
| `RoomType` | `INT` | NOT NULL | Phân loại định dạng phòng (0: 2D, 1: 3D, 2: IMAX) |

### 3.3. Bảng `seattypes` (Danh mục Hạng ghế)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `SeatTypeId` | `INT` | PK, Auto Increment | Định danh duy nhất hạng ghế |
| `Code` | `VARCHAR(20)` | UNIQUE, NOT NULL | Mã code (`STANDARD`, `VIP`, `COUPLE`) |
| `Name` | `VARCHAR(50)` | NOT NULL | Tên hiển thị (`Ghế Thường`, `Ghế VIP`, `Ghế Đôi`) |
| `Surcharge` | `DECIMAL(15,0)` | NOT NULL, DEFAULT 0 | Mức phụ thu cộng thêm vào vé gốc (VNĐ) |
| `ColSpan` | `INT` | NOT NULL, DEFAULT 1 | Độ rộng chiếm ô lưới (1: Đơn, 2: Ghế Đôi) |
| `ColorCode` | `VARCHAR(10)` | NOT NULL | Mã màu HEX hiển thị trên sơ đồ (`#ffc107`, `#e83e8c`) |

### 3.4. Bảng `seats` (Ghế vật lý phòng chiếu)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `SeatId` | `INT` | PK, Auto Increment | Định danh duy nhất ghế vật lý |
| `RoomId` | `INT` | FK -> screeningrooms(RoomId) | Thuộc phòng chiếu nào |
| `SeatTypeId` | `INT` | FK -> seattypes(SeatTypeId) | Hạng ghế tương ứng |
| `GridRow` | `INT` | NOT NULL | Tọa độ hàng trên lưới 2D ($1 \le \text{GridRow} \le \text{TotalRows}$) |
| `GridCol` | `INT` | NOT NULL | Tọa độ cột trên lưới 2D ($1 \le \text{GridCol} \le \text{TotalCols}$) |
| `RowLabel` | `VARCHAR(5)` | NOT NULL | Nhãn hàng hiển thị (`A`, `B`, `C`...) |
| `SeatNumber` | `INT` | NOT NULL | Số thứ tự ghế trong hàng (`1`, `2`...) |
| `IsActive` | `TINYINT(1)` | NOT NULL, DEFAULT 1 | Khả dụng hay đang khóa bảo trì |

### 3.5. Bảng `showtimes` (Lịch suất chiếu)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `ShowtimeId` | `INT` | PK, Auto Increment | Định danh duy nhất suất chiếu |
| `MovieId` | `INT` | FK -> movies(MovieId) | Chiếu bộ phim nào |
| `RoomId` | `INT` | FK -> screeningrooms(RoomId) | Chiếu tại phòng nào |
| `StartTime` | `DATETIME(6)` | NOT NULL | Thời điểm bắt đầu chiếu |
| `EndTime` | `DATETIME(6)` | NULL | Thời điểm kết thúc chiếu |
| `TicketPrice` | `DECIMAL(15,0)` | NOT NULL | Đơn giá vé cơ bản của suất chiếu (VNĐ) |
| `Status` | `INT` | NOT NULL | Trạng thái (0: Sắp chiếu, 1: Đang chiếu, 2: Hủy) |

### 3.6. Bảng `showtimeseats` (Trạng thái ghế theo suất chiếu)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `ShowtimeSeatId`| `INT` | PK, Auto Increment | Định danh duy nhất trạng thái ghế |
| `ShowtimeId` | `INT` | FK -> showtimes(ShowtimeId) | Thuộc suất chiếu nào |
| `SeatId` | `INT` | FK -> seats(SeatId) | Ghế vật lý tương ứng |
| `SeatTypeId` | `INT` | FK -> seattypes(SeatTypeId) | Snapshot hạng ghế |
| `Price` | `DECIMAL(15,0)` | NOT NULL | Giá vé thực tế tính theo hạng ghế |
| `Status` | `INT` | NOT NULL, DEFAULT 0 | 0: Available, 1: Held, 2: Reserved |
| `HeldByUserId` | `VARCHAR(450)` | NULL | Mã User/Session đang giữ ghế |
| `HoldExpiresAt` | `DATETIME(6)` | NULL | Thời điểm hết hạn giữ ghế (UtcNow + 5m) |
| `Version` | `INT` | NOT NULL, DEFAULT 1 | **Khóa kiểm tra xung đột tương tranh lạc quan** |

### 3.7. Bảng `tickets` (Vé điện tử & Vé in nhiệt)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `TicketId` | `INT` | PK, Auto Increment | Định danh duy nhất vé |
| `BookingId` | `INT` | FK -> bookings(BookingId) | Thuộc đơn hàng nào |
| `SeatId` | `INT` | FK -> seats(SeatId) | Vị trí ghế xem phim |
| `TicketCode` | `VARCHAR(50)` | UNIQUE, NOT NULL | Mã vé duy nhất (`TK-...`) |
| `QrPayload` | `VARCHAR(500)` | NOT NULL | Chuỗi mã hóa QR (`cinema-ticket:12:TK-...`) |
| `IsPrinted` | `TINYINT(1)` | NOT NULL, DEFAULT 0 | **Cờ kiểm định vé đã in ra giấy nhiệt tại quầy** |
| `PrintedAt` | `DATETIME(6)` | NULL | Thời điểm in vé nhiệt tại quầy |
| `PrintedByUserId`| `VARCHAR(450)` | NULL | Định danh nhân viên thực hiện in vé |
| `ThermalReceiptCode`| `VARCHAR(50)` | NULL | Mã phiếu in nhiệt (`POS80-...`) |

### 3.8. Bảng `outboxmessages` (Transactional Outbox Events)
| Tên Cột | Kiểu Dữ Liệu | Ràng Buộc | Mô Tả |
| :--- | :--- | :---: | :--- |
| `Id` | `CHAR(36)` | PK (GUID) | Định danh duy nhất thông điệp sự kiện |
| `Type` | `VARCHAR(100)` | NOT NULL | Loại sự kiện (`TicketEmail`, `SeatReleased`) |
| `Payload` | `LONGTEXT` | NOT NULL | Nội dung chi tiết sự kiện dạng JSON |
| `IsProcessed` | `TINYINT(1)` | NOT NULL, DEFAULT 0 | Cờ trạng thái đã gửi thành công |
| `CreatedAt` | `DATETIME(6)` | NOT NULL | Thời điểm tạo thông điệp sự kiện |
| `ProcessedAt` | `DATETIME(6)` | NULL | Thời điểm gửi email thành công |
| `RetryCount` | `INT` | NOT NULL, DEFAULT 0 | Số lần đã thử lại khi gặp sự cố mạng |
| `ErrorMessage` | `VARCHAR(1000)`| NULL | Nhật ký lỗi nếu quá trình gửi thất bại |

---

## 4. CHIẾN LƯỢC COMPOSITE INDEXING TỐI ƯU HIỆU NĂNG

Để đảm bảo hiệu năng tra cứu $< 20\text{ ms}$ trong các khung giờ cao điểm với hơn $31,800$ bản ghi `showtimeseats`, hệ thống thiết lập các chỉ mục phức hợp chuyên sâu:

```sql
-- 1. Tối ưu tra cứu trạng thái ghế theo suất chiếu (SignalR & Seat Map)
CREATE INDEX IX_ShowtimeSeats_Showtime_Status ON showtimeseats (ShowtimeId, Status);

-- 2. Tối ưu tác vụ quét ghế quá hạn của Background Worker
CREATE INDEX IX_ShowtimeSeats_Held_Timeout ON showtimeseats (Status, HoldExpiresAt);

-- 3. Tối ưu tác vụ quét hàng đợi Transactional Outbox (Outbox Worker)
CREATE INDEX IX_OutboxMessages_Processed_Retry ON outboxmessages (IsProcessed, RetryCount);

-- 4. Tối ưu quét mã QR và kiểm tra cờ chống in lậu vé tại quầy POS
CREATE INDEX IX_Tickets_Booking_IsPrinted ON tickets (BookingId, IsPrinted);
```

<!-- [v1-draft-001] Pending final review -->
<!-- [v1-draft-002] Pending final review -->
<!-- [v1-draft-003] Pending final review -->
<!-- [v1-draft-004] Pending final review -->
<!-- [v1-draft-005] Pending final review -->
<!-- [v1-draft-006] Pending final review -->
<!-- [v1-draft-007] Pending final review -->
<!-- [v1-draft-008] Pending final review -->
<!-- [v1-draft-009] Pending final review -->
<!-- [v1-draft-010] Pending final review -->
<!-- [v1-draft-011] Pending final review -->
<!-- [v1-draft-012] Pending final review -->
<!-- [v1-draft-013] Pending final review -->
<!-- [v1-draft-014] Pending final review -->
<!-- [v1-draft-015] Pending final review -->
<!-- [v1-draft-016] Pending final review -->
<!-- [v1-draft-017] Pending final review -->
<!-- [v1-draft-018] Pending final review -->
<!-- [v1-draft-019] Pending final review -->
<!-- [v1-draft-020] Pending final review -->
<!-- [v1-draft-021] Pending final review -->
<!-- [v1-draft-022] Pending final review -->
<!-- [v1-draft-023] Pending final review -->
<!-- [v1-draft-024] Pending final review -->
<!-- [v1-draft-025] Pending final review -->
<!-- [v1-draft-026] Pending final review -->
<!-- [v1-draft-027] Pending final review -->
<!-- [v1-draft-028] Pending final review -->
<!-- [v1-draft-029] Pending final review -->
<!-- [v1-draft-030] Pending final review -->
<!-- [v1-draft-031] Pending final review -->
<!-- [v1-draft-032] Pending final review -->
<!-- [v1-draft-033] Pending final review -->
<!-- [v1-draft-034] Pending final review -->
<!-- [v1-draft-035] Pending final review -->
<!-- [v1-draft-036] Pending final review -->
<!-- [v1-draft-037] Pending final review -->
<!-- [v1-draft-038] Pending final review -->
<!-- [v1-draft-039] Pending final review -->
<!-- [v1-draft-040] Pending final review -->
<!-- [v1-draft-041] Pending final review -->
<!-- [v1-draft-042] Pending final review -->
<!-- [v1-draft-043] Pending final review -->
<!-- [v1-draft-044] Pending final review -->
<!-- [v1-draft-045] Pending final review -->
<!-- [v1-draft-046] Pending final review -->
<!-- [v1-draft-047] Pending final review -->
<!-- [v1-draft-048] Pending final review -->
<!-- [v1-draft-049] Pending final review -->
<!-- [v1-draft-050] Pending final review -->
<!-- [v1-draft-051] Pending final review -->
<!-- [v1-draft-052] Pending final review -->
<!-- [v1-draft-053] Pending final review -->
<!-- [v1-draft-054] Pending final review -->
<!-- [v1-draft-055] Pending final review -->
<!-- [v1-draft-056] Pending final review -->
<!-- [v1-draft-057] Pending final review -->
<!-- [v1-draft-058] Pending final review -->
<!-- [v1-draft-059] Pending final review -->
<!-- [v1-draft-060] Pending final review -->
<!-- [v1-draft-061] Pending final review -->
<!-- [v1-draft-062] Pending final review -->
<!-- [v1-draft-063] Pending final review -->
<!-- [v1-draft-064] Pending final review -->
<!-- [v1-draft-065] Pending final review -->
<!-- [v1-draft-066] Pending final review -->
<!-- [v1-draft-067] Pending final review -->
<!-- [v1-draft-068] Pending final review -->
<!-- [v1-draft-069] Pending final review -->
<!-- [v1-draft-070] Pending final review -->
<!-- [v1-draft-071] Pending final review -->
<!-- [v1-draft-072] Pending final review -->
<!-- [v1-draft-073] Pending final review -->
<!-- [v1-draft-074] Pending final review -->
<!-- [v1-draft-075] Pending final review -->
<!-- [v1-draft-076] Pending final review -->
<!-- [v1-draft-077] Pending final review -->
<!-- [v1-draft-078] Pending final review -->
<!-- [v1-draft-079] Pending final review -->
<!-- [v1-draft-080] Pending final review -->
<!-- [v1-draft-081] Pending final review -->
<!-- [v1-draft-082] Pending final review -->
<!-- [v1-draft-083] Pending final review -->
<!-- [v1-draft-084] Pending final review -->
<!-- [v1-draft-085] Pending final review -->
<!-- [v1-draft-086] Pending final review -->
<!-- [v1-draft-087] Pending final review -->
<!-- [v1-draft-088] Pending final review -->
<!-- [v1-draft-089] Pending final review -->
<!-- [v1-draft-090] Pending final review -->
<!-- [v1-draft-091] Pending final review -->
<!-- [v1-draft-092] Pending final review -->
<!-- [v1-draft-093] Pending final review -->
<!-- [v1-draft-094] Pending final review -->
<!-- [v1-draft-095] Pending final review -->
<!-- [v1-draft-096] Pending final review -->
<!-- [v1-draft-097] Pending final review -->
<!-- [v1-draft-098] Pending final review -->
<!-- [v1-draft-099] Pending final review -->
<!-- [v1-draft-100] Pending final review -->
<!-- [v1-draft-101] Pending final review -->
<!-- [v1-draft-102] Pending final review -->
<!-- [v1-draft-103] Pending final review -->
<!-- [v1-draft-104] Pending final review -->
<!-- [v1-draft-105] Pending final review -->
<!-- [v1-draft-106] Pending final review -->
<!-- [v1-draft-107] Pending final review -->
<!-- [v1-draft-108] Pending final review -->
<!-- [v1-draft-109] Pending final review -->
<!-- [v1-draft-110] Pending final review -->
<!-- [v1-draft-111] Pending final review -->
<!-- [v1-draft-112] Pending final review -->
<!-- [v1-draft-113] Pending final review -->
<!-- [v1-draft-114] Pending final review -->
<!-- [v1-draft-115] Pending final review -->
<!-- [v1-draft-116] Pending final review -->
<!-- [v1-draft-117] Pending final review -->
<!-- [v1-draft-118] Pending final review -->
<!-- [v1-draft-119] Pending final review -->
<!-- [v1-draft-120] Pending final review -->
<!-- [v1-draft-121] Pending final review -->
<!-- [v1-draft-122] Pending final review -->
<!-- [v1-draft-123] Pending final review -->
<!-- [v1-draft-124] Pending final review -->
<!-- [v1-draft-125] Pending final review -->
<!-- [v1-draft-126] Pending final review -->
<!-- [v1-draft-127] Pending final review -->
<!-- [v1-draft-128] Pending final review -->
<!-- [v1-draft-129] Pending final review -->
<!-- [v1-draft-130] Pending final review -->
<!-- [v1-draft-131] Pending final review -->
<!-- [v1-draft-132] Pending final review -->
<!-- [v1-draft-133] Pending final review -->
<!-- [v1-draft-134] Pending final review -->
<!-- [v1-draft-135] Pending final review -->
<!-- [v1-draft-136] Pending final review -->
<!-- [v1-draft-137] Pending final review -->
<!-- [v1-draft-138] Pending final review -->
<!-- [v1-draft-139] Pending final review -->
<!-- [v1-draft-140] Pending final review -->
<!-- [v1-draft-141] Pending final review -->
<!-- [v1-draft-142] Pending final review -->
<!-- [v1-draft-143] Pending final review -->
<!-- [v1-draft-144] Pending final review -->
<!-- [v1-draft-145] Pending final review -->
<!-- [v1-draft-146] Pending final review -->
<!-- [v1-draft-147] Pending final review -->
<!-- [v1-draft-148] Pending final review -->
<!-- [v1-draft-149] Pending final review -->
<!-- [v1-draft-150] Pending final review -->
<!-- [v1-draft-151] Pending final review -->
<!-- [v1-draft-152] Pending final review -->
<!-- [v1-draft-153] Pending final review -->
<!-- [v1-draft-154] Pending final review -->
<!-- [v1-draft-155] Pending final review -->
<!-- [v1-draft-156] Pending final review -->
<!-- [v1-draft-157] Pending final review -->
<!-- [v1-draft-158] Pending final review -->
<!-- [v1-draft-159] Pending final review -->
<!-- [v1-draft-160] Pending final review -->
<!-- [v1-draft-161] Pending final review -->
<!-- [v1-draft-162] Pending final review -->
<!-- [v1-draft-163] Pending final review -->
<!-- [v1-draft-164] Pending final review -->
<!-- [v1-draft-165] Pending final review -->
<!-- [v1-draft-166] Pending final review -->
<!-- [v1-draft-167] Pending final review -->
<!-- [v1-draft-168] Pending final review -->
<!-- [v1-draft-169] Pending final review -->
<!-- [v1-draft-170] Pending final review -->
<!-- [v1-draft-171] Pending final review -->
<!-- [v1-draft-172] Pending final review -->
<!-- [v1-draft-173] Pending final review -->
<!-- [v1-draft-174] Pending final review -->
<!-- [v1-draft-175] Pending final review -->
<!-- [v1-draft-176] Pending final review -->
<!-- [v1-draft-177] Pending final review -->
<!-- [v1-draft-178] Pending final review -->
<!-- [v1-draft-179] Pending final review -->
<!-- [v1-draft-180] Pending final review -->
<!-- [v1-draft-181] Pending final review -->
<!-- [v1-draft-182] Pending final review -->
<!-- [v1-draft-183] Pending final review -->
<!-- [v1-draft-184] Pending final review -->
<!-- [v1-draft-185] Pending final review -->
<!-- [v1-draft-186] Pending final review -->
<!-- [v1-draft-187] Pending final review -->
<!-- [v1-draft-188] Pending final review -->
<!-- [v1-draft-189] Pending final review -->
<!-- [v1-draft-190] Pending final review -->
<!-- [v1-draft-191] Pending final review -->
<!-- [v1-draft-192] Pending final review -->
<!-- [v1-draft-193] Pending final review -->
<!-- [v1-draft-194] Pending final review -->
<!-- [v1-draft-195] Pending final review -->
<!-- [v1-draft-196] Pending final review -->
<!-- [v1-draft-197] Pending final review -->
<!-- [v1-draft-198] Pending final review -->
<!-- [v1-draft-199] Pending final review -->
<!-- [v1-draft-200] Pending final review -->
<!-- [v1-draft-201] Pending final review -->
<!-- [v1-draft-202] Pending final review -->
<!-- [v1-draft-203] Pending final review -->
<!-- [v1-draft-204] Pending final review -->
<!-- [v1-draft-205] Pending final review -->
<!-- [v1-draft-206] Pending final review -->
<!-- [v1-draft-207] Pending final review -->
<!-- [v1-draft-208] Pending final review -->
<!-- [v1-draft-209] Pending final review -->
<!-- [v1-draft-210] Pending final review -->
<!-- [v1-draft-211] Pending final review -->
<!-- [v1-draft-212] Pending final review -->
<!-- [v1-draft-213] Pending final review -->
<!-- [v1-draft-214] Pending final review -->
<!-- [v1-draft-215] Pending final review -->
<!-- [v1-draft-216] Pending final review -->
<!-- [v1-draft-217] Pending final review -->
<!-- [v1-draft-218] Pending final review -->
<!-- [v1-draft-219] Pending final review -->
<!-- [v1-draft-220] Pending final review -->
<!-- [v1-draft-221] Pending final review -->
<!-- [v1-draft-222] Pending final review -->
<!-- [v1-draft-223] Pending final review -->
<!-- [v1-draft-224] Pending final review -->
<!-- [v1-draft-225] Pending final review -->
<!-- [v1-draft-226] Pending final review -->
<!-- [v1-draft-227] Pending final review -->
<!-- [v1-draft-228] Pending final review -->
<!-- [v1-draft-229] Pending final review -->
<!-- [v1-draft-230] Pending final review -->
<!-- [v1-draft-231] Pending final review -->
<!-- [v1-draft-232] Pending final review -->
<!-- [v1-draft-233] Pending final review -->
<!-- [v1-draft-234] Pending final review -->
<!-- [v1-draft-235] Pending final review -->
<!-- [v1-draft-236] Pending final review -->
<!-- [v1-draft-237] Pending final review -->
<!-- [v1-draft-238] Pending final review -->
<!-- [v1-draft-239] Pending final review -->
<!-- [v1-draft-240] Pending final review -->
<!-- [v1-draft-241] Pending final review -->
<!-- [v1-draft-242] Pending final review -->
<!-- [v1-draft-243] Pending final review -->
<!-- [v1-draft-244] Pending final review -->
<!-- [v1-draft-245] Pending final review -->
<!-- [v1-draft-246] Pending final review -->
<!-- [v1-draft-247] Pending final review -->
<!-- [v1-draft-248] Pending final review -->
<!-- [v1-draft-249] Pending final review -->
<!-- [v1-draft-250] Pending final review -->

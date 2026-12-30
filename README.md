# Đề tài 09: Hệ thống Đặt lịch khám và Quản lý Hàng đợi (vClinic Enterprise)

Hệ thống phân tán xây dựng theo **Đề tài 09** trên nền tảng **.NET 8**, **RabbitMQ**, **SignalR** và **SQLite (EF Core, WAL mode)**. Dự án đáp ứng đầy đủ yêu cầu tối thiểu của đề tài đồng thời mở rộng các tính năng vận hành chuẩn doanh nghiệp (xác thực PBKDF2/JWT, phân quyền theo vai trò, phân trang & tìm kiếm, gọi lại/hoàn tất lượt, thống kê KPI, xử lý lỗi RFC 7807, CI GitHub Actions và giao diện vClinic v4).

---

## 1. Đối chiếu yêu cầu Đề tài 09

| Yêu cầu trong Đề tài 09 | Trạng thái | Hiện thực trong hệ thống |
| --- | :---: | --- |
| 1. Tra cứu bác sĩ/phòng khám & khung giờ còn chỗ | ✅ | `GET /doctors`, `GET /doctors/{id}/slots` |
| 2. Đặt hoặc hủy lịch khám | ✅ | `POST /appointments`, `DELETE /appointments/{id}` |
| 3. Đưa yêu cầu cấp số vào RabbitMQ bất đồng bộ | ✅ | `AppointmentApi` publish `QueueNumberRequestedMessage` vào queue `queue.number.request` |
| 4. Queue Worker sinh số thứ tự & cập nhật hàng đợi | ✅ | `QueueWorker` consume manual ACK, khóa theo bác sĩ + transaction + idempotency |
| 5. Cập nhật lượt đang phục vụ của từng bác sĩ | ✅ | `POST /queues/{doctorId}/next`, `/recall`, `/complete` |
| 6. Phát sự kiện khi số thứ tự hoặc lượt phục vụ thay đổi | ✅ | Topic exchange `clinic.queue.events` (`queue.number.assigned`, `queue.serving.changed`, `appointment.cancelled`) |
| 7. Notification Service gửi cập nhật real-time bằng SignalR | ✅ | Hub `/hubs/queue`, đẩy tới group `doctor-{id}` và `appointment-{id}` |
| 8. Tra cứu lịch hẹn & trạng thái hàng đợi hiện tại | ✅ | `GET /appointments/{id}`, `GET /queues/{doctorId}` |
| Dữ liệu tối thiểu (bệnh nhân, bác sĩ/phòng, khung giờ, số TT, trạng thái) | ✅ | `Appointment`, `Doctor`, `TimeSlot`, `DoctorQueueState`, `AppointmentStatus` |

---

## 2. Kiến trúc hệ thống

```mermaid
flowchart LR
    Web["WebClient vClinic v4<br/>(:5000)"]
    Api["AppointmentApi<br/>(:5001 · REST + JWT + Swagger)"]
    Worker["QueueWorker<br/>(BackgroundService)"]
    Notifier["NotificationService<br/>(:5002 · SignalR Hub)"]
    Db[("SQLite (WAL)<br/>clinicqueue.db")]
    Mq[["RabbitMQ<br/>(:5672 / UI :15672)"]]

    Web -- "REST API (Bearer JWT)" --> Api
    Notifier -- "SignalR (/hubs/queue)" --> Web

    Api -- "EF Core (WAL)" --> Db
    Worker -- "EF Core (WAL)" --> Db

    Api -- "Publish: queue.number.request" --> Mq
    Api -- "Publish: clinic.queue.events" --> Mq
    Mq -- "Consume: queue.number.request" --> Worker
    Worker -- "Publish: queue.number.assigned" --> Mq
    Mq -- "Consume: notification.queue.events" --> Notifier
```

### Cấu trúc thư mục

| Project / Thư mục | Cổng | Vai trò |
| --- | --- | --- |
| `src/ClinicQueue.Shared` | *(Library)* | Domain models (`Doctor`, `TimeSlot`, `Appointment`, `DoctorQueueState`, `AppUser`), `ClinicDbContext`, `SeedData`, DTOs, bảo mật (`PasswordHasher` PBKDF2-SHA256, `SimpleJwtService` HS256), RabbitMQ topology & `RabbitMqPublisher`. |
| `src/ClinicQueue.AppointmentApi` | `5001` | ASP.NET Core 8 Minimal API: REST endpoints chuẩn Đề 09, Auth/RBAC, tìm kiếm/phân trang, thống kê KPI, global exception handler (RFC 7807 `ProblemDetails`), SQLite WAL & Swagger UI (`/swagger`). |
| `src/ClinicQueue.QueueWorker` | *(Worker)* | .NET 8 `BackgroundService` tiêu thụ `queue.number.request` (`autoAck: false`), dùng `SemaphoreSlim` theo từng bác sĩ + DB transaction để cấp số tuần tự, đảm bảo idempotency, đẩy poison message vào **Dead-Letter Queue** (`queue.number.request.dlq`) và phát `QueueNumberAssignedEvent`. |
| `src/ClinicQueue.NotificationService` | `5002` | ASP.NET Core 8 + SignalR Hub (`/hubs/queue`). Lắng nghe `notification.queue.events` (bind `#` vào `clinic.queue.events`) và broadcast real-time tới client. |
| `src/ClinicQueue.WebClient` | `5000` | Giao diện web tĩnh chuẩn tiếng Việt theo phong cách **vClinic** (font `Be Vietnam Pro`, không emoji, đóng gói sẵn `wwwroot/lib/signalr.min.js` chạy offline, không cần Node/npm): màn hình Đăng nhập/Đăng ký, Đặt lịch 3 bước, Lịch hẹn của tôi, Bảng gọi số + Chế độ TV sảnh chờ + âm báo, Quản lý lịch hẹn, Báo cáo vận hành, Thêm bác sĩ/khung giờ & Xuất CSV. |
| `tests/ClinicQueue.Tests` | *(Tests)* | Bộ kiểm thử tự động **xUnit** cho `PasswordHasher`, `SimpleJwtService`, `SeedData` idempotent, unique index `TimeSlots`, `TimeSlotDto` và topology DLQ. |
| `deploy/` | — | Dockerfile multi-stage tối ưu cho từng service (`sdk:8.0` → `aspnet:8.0` / `runtime:8.0`). |
| `.github/workflows/ci.yml` | — | Pipeline CI tự động restore và build `Release` trên GitHub Actions. |

---

## 3. Tài khoản dùng thử & Xác thực (Auth / RBAC)

Hệ thống băm mật khẩu bằng **PBKDF2-SHA256** (100.000 vòng + salt ngẫu nhiên 16 bytes) và cấp token **JWT HS256** (thời hạn 12 giờ, cấu hình qua biến môi trường `JWT_SECRET`).

| Vai trò | Email | Mật khẩu | Chức năng trên giao diện |
| --- | --- | --- | --- |
| **Bệnh nhân** (`Patient`) | `benhnhan@clinic.vn` | `Patient@123` | Đặt lịch khám, xem/hủy *Lịch hẹn của tôi*, theo dõi hàng đợi trực tiếp |
| **Bác sĩ** (`Doctor`) | `bacsi@clinic.vn` | `Doctor@123` | Điều phối gọi số (*Gọi số tiếp theo*, *Gọi lại*, *Hoàn tất lượt*), quản lý toàn bộ lịch hẹn |
| **Quản trị viên** (`Admin`) | `admin@clinic.vn` | `Admin@123` | Toàn bộ quyền trên + *Báo cáo & Phòng khám*, thêm bác sĩ mới |

> Có thể bấm **Bảng gọi số công khai** ngay tại màn hình đăng nhập để treo màn hình TV sảnh chờ mà không cần đăng nhập.

---

## 4. RabbitMQ Topology & SignalR Events

| Thành phần | Tên | Loại / Routing Key | Producer → Consumer |
| --- | --- | --- | --- |
| Work Queue | `queue.number.request` | Durable queue | `AppointmentApi` → `QueueWorker` (`QueueNumberRequestedMessage`) |
| Events Exchange | `clinic.queue.events` | Durable topic exchange | `QueueWorker` / `AppointmentApi` → Broker |
| Routing Key | `queue.number.assigned` | `QueueNumberAssignedEvent` | `QueueWorker` → `NotificationService` |
| Routing Key | `queue.serving.changed` | `CurrentServingChangedEvent` | `AppointmentApi` → `NotificationService` |
| Routing Key | `appointment.cancelled` | `AppointmentCancelledEvent` | `AppointmentApi` → `NotificationService` |
| Dead-Letter Exchange | `clinic.queue.dlx` | Durable direct exchange | `QueueWorker` (poison message) |
| Dead-Letter Queue | `queue.number.request.dlq` | Routing key `queue.number.request.dead` | Lưu message lỗi JSON/payload kèm header `x-error-reason` |
| Notification Queue | `notification.queue.events` | Durable queue (bind `#`) | `NotificationService` |

**SignalR Hub (`http://localhost:5002/hubs/queue`)**:
- Client gọi: `JoinDoctorGroup(int doctorId)`, `LeaveDoctorGroup(int doctorId)`, `JoinAppointmentGroup(Guid appointmentId)`, `LeaveAppointmentGroup(Guid appointmentId)`.
- Server đẩy: `QueueNumberAssigned`, `ServingChanged`, `AppointmentCancelled`.

---

## 5. Danh sách API Endpoints

Base URL: `http://localhost:5001` (Swagger UI: `http://localhost:5001/swagger`, truy cập `/` sẽ tự chuyển hướng sang `/swagger`).

### A. API tối thiểu bắt buộc theo Đề tài 09

| Phương thức | Endpoint | Mô tả |
| --- | --- | --- |
| `GET` | `/doctors` | Danh sách bác sĩ đang hoạt động. |
| `GET` | `/doctors/{id}/slots` | Khung giờ khám và số chỗ còn trống theo ngày (`?date=`). |
| `POST` | `/appointments` | Đặt lịch mới (`Pending`), tăng `BookedCount`, đẩy `queue.number.request` vào RabbitMQ (`202 Accepted`). Validate SĐT (`400`) và sức chứa (`409`). |
| `GET` | `/appointments/{id}` | Tra cứu chi tiết một lịch hẹn theo `Guid`. |
| `DELETE` | `/appointments/{id}` | Hủy lịch hẹn (`Cancelled`), hoàn chỗ trống và phát `appointment.cancelled` (chặn hủy lịch đã `Completed` với `409`). |
| `GET` | `/queues/{doctorId}` | Trạng thái hàng đợi hiện tại (`CurrentServingNumber`, `LastIssuedNumber`, `TotalWaiting`, danh sách `Entries`). |

### B. API mở rộng chuẩn doanh nghiệp (có phân quyền JWT ở tầng server)

| Phương thức | Endpoint | Quyền | Mô tả |
| --- | --- | --- | --- |
| `POST` | `/auth/register` | Công khai | Đăng ký tài khoản bệnh nhân mới (`201` / trùng email `409`). |
| `POST` | `/auth/login` | Công khai | Đăng nhập và nhận JWT (`200` / sai mật khẩu `401`). |
| `GET` | `/auth/me` | Đã đăng nhập | Lấy thông tin người dùng hiện tại từ Bearer JWT (`401` nếu thiếu/hết hạn). |
| `POST` | `/auth/logout` | Công khai | Đăng xuất phía phiên làm việc. |
| `GET` | `/appointments/my` | Đã đăng nhập | Lấy danh sách lịch hẹn của bệnh nhân đang đăng nhập. |
| `GET` | `/appointments` | `Doctor`, `Admin` | Tìm kiếm & lọc phân trang (`?search=&doctorId=&status=&date=&page=&pageSize=`). |
| `POST` | `/appointments/{id}/retry-queue` | `Doctor`, `Admin` | Gửi lại yêu cầu cấp số cho lịch đang kẹt ở `Pending`. |
| `POST` | `/doctors` | `Admin` | Thêm bác sĩ/phòng khám mới (tự sinh 6 khung giờ hôm nay, chặn trùng phòng `409`). |
| `POST` | `/doctors/{id}/slots` | `Admin` | Thêm khung giờ tùy chỉnh (chặn trùng giờ `409`). |
| `POST` | `/queues/{doctorId}/next` | `Doctor`, `Admin` | Chuyển `Serving` hiện tại sang `Completed`, gọi số `Queued` nhỏ nhất tiếp theo và phát `queue.serving.changed`. |
| `POST` | `/queues/{doctorId}/recall` | `Doctor`, `Admin` | Gọi lại số đang phục vụ (phát lại sự kiện RabbitMQ + SignalR). |
| `POST` | `/queues/{doctorId}/complete` | `Doctor`, `Admin` | Hoàn tất lượt đang phục vụ hiện tại. |
| `GET` | `/stats/overview` | `Admin` | Thống kê KPI toàn phòng khám & công suất từng bác sĩ. |
| `GET` | `/health` | Công khai | Health check (`AppointmentApi`: `:5001/health`, `NotificationService`: `:5002/health`, `WebClient`: `:5000/health`). |

> **Ghi chú mở rộng lên Production nhiều server**: Hiện dùng SQLite (WAL) và `SemaphoreSlim` trong bộ nhớ để demo 0-config qua Docker Compose; khi mở rộng nhiều replica có thể chuyển sang **PostgreSQL**, **Redis distributed lock** / **Redis SignalR backplane**, và **Transactional Outbox**.

---

## 6. Hướng dẫn chạy hệ thống

### Cách 1: Docker Compose (Khuyến nghị)

1. *(Tùy chọn)* Sao chép `.env.example` thành `.env` và đổi `JWT_SECRET` / mật khẩu RabbitMQ nếu triển khai thật.
2. Khởi chạy toàn bộ 5 services:

```bash
docker compose up --build -d
```

Truy cập:
- **Web App (vClinic v4)**: `http://localhost:5000`
- **Appointment API & Swagger**: `http://localhost:5001/swagger`
- **Notification Service (SignalR Hub)**: `http://localhost:5002/hubs/queue`
- **RabbitMQ Management UI**: `http://localhost:15672` (mặc định `guest` / `guest`)

Dừng hệ thống:

```bash
docker compose down        # giữ dữ liệu volumes
docker compose down -v     # xóa cả volumes
```

### Cách 2: Chạy trực tiếp bằng `dotnet run`

Yêu cầu .NET 8 SDK và RabbitMQ đang chạy tại `localhost:5672`.

```bash
dotnet build ClinicQueueSystem.sln --configuration Release
```

Sau đó mở 4 terminal chạy song song:

```bash
dotnet run --project src/ClinicQueue.AppointmentApi
dotnet run --project src/ClinicQueue.QueueWorker
dotnet run --project src/ClinicQueue.NotificationService
dotnet run --project src/ClinicQueue.WebClient
```

> Lưu ý: khi chạy local, đặt biến môi trường `ConnectionStrings__DefaultConnection` của `AppointmentApi` và `QueueWorker` cùng trỏ tới **một file** `clinicqueue.db` duy nhất.

---

## 7. Kịch bản kiểm thử End-to-End

1. Mở `http://localhost:5000` trên **2 tab** (Tab A: đăng nhập *Bệnh nhân*, Tab B: đăng nhập *Bác sĩ* hoặc *Bảng gọi số công khai*).
2. Ở Tab A, đặt lịch khám cho phòng `P101` (Nội khoa) → nhận trạng thái ban đầu `Pending`.
3. `QueueWorker` tiêu thụ message từ RabbitMQ, gán số thứ tự (`#1`), đổi `Queued` và phát `QueueNumberAssignedEvent` → cả Tab A và Tab B tự động cập nhật real-time qua SignalR.
4. Ở Tab B (tài khoản *Bác sĩ*), bấm **Gọi số tiếp theo** → số `#1` chuyển `Serving` kèm âm báo chuông và cập nhật đồng thời trên màn hình TV sảnh chờ.
5. Thử nút **Gọi lại** và **Hoàn tất lượt** để xác nhận vòng đời `Pending → Queued → Serving → Completed`.
6. Đặt thêm lịch mới và thử **Hủy lịch** từ mục *Lịch hẹn của tôi* để xác nhận trạng thái `Cancelled`, hoàn lại số chỗ trống và cập nhật bảng hàng đợi tức thì.

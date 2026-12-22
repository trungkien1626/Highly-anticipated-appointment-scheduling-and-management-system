# Đề tài 09: Hệ thống Đặt lịch khám và Quản lý Hàng đợi thời gian thực

Hệ thống phân tán xây dựng trên nền tảng **.NET 8**, **RabbitMQ**, **SignalR** và **SQLite (EF Core)** phục vụ đặt lịch khám bệnh trực tuyến, cấp số thứ tự bất đồng bộ theo từng bác sĩ và cập nhật trạng thái hàng đợi theo thời gian thực tới trình duyệt người dùng.

---

## 1. Mô tả Đề tài 09 & Kiến trúc hệ thống

### Mục tiêu bài toán
- Cho phép bệnh nhân xem danh sách bác sĩ, khung giờ khám còn trống và đặt lịch trực tuyến.
- Không chặn (non-blocking) khi cấp số thứ tự: yêu cầu đặt lịch được đẩy vào **RabbitMQ**, **QueueWorker** tiêu thụ và cấp số thứ tự tuần tự, đảm bảo an toàn đồng thời (idempotent + khóa theo bác sĩ).
- Đẩy thông báo thời gian thực qua **SignalR** khi có số mới được cấp, khi bác sĩ gọi số tiếp theo hoặc khi bệnh nhân hủy lịch.
- Hỗ trợ tra cứu trạng thái lịch hẹn, theo dõi bảng hàng đợi trực tiếp và hủy lịch.

### Sơ đồ kiến trúc (ASCII)

```text
+-------------------------------------------------------------------------+
|                       WebClient (http://localhost:5000)                 |
|  Đặt lịch | Tra cứu & Hủy | Bảng hàng đợi Real-time | Gọi số tiếp theo  |
+-------------------+---------------------------------+-------------------+
                    | REST API (HTTP)                 | SignalR (WebSocket)
                    v                                 ^
+--------------------------------------+   +------------------------------+
|  AppointmentApi (localhost:5001)     |   | NotificationService (:5002)  |
|  - /doctors, /slots, /appointments   |   | - SignalR Hub: /hubs/queue   |
|  - /queues/{doctorId}, /next         |   | - Group: doctor-{id},        |
|  - Swagger UI                        |   |          appointment-{id}    |
+----------+-----------------+---------+   +--------------+---------------+
           |                 |                            ^
   EF Core | SQLite          | Publish                    | Consume
           v                 v                            |
+------------------+  +-----------------------------------+---------------+
|  clinicqueue.db  |  |        RabbitMQ (AMQP :5672 / UI :15672)          |
|  (Shared Volume) |  |  - Queue:    queue.number.request                 |
+------------------+  |  - Exchange: clinic.queue.events (topic)          |
           ^          |  - Queue:    notification.queue.events (bind #)   |
   EF Core | SQLite   +-------------------+---------------+---------------+
           |                              | Consume       ^ Publish
           |                              v               |
           |          +-------------------+---------------+---------------+
           +----------+              QueueWorker (BackgroundService)      |
                      |  - Cấp QueueNumber an toàn theo từng bác sĩ       |
                      |  - Cập nhật Appointment.Status = Queued           |
                      |  - Phát QueueNumberAssignedEvent                  |
                      +---------------------------------------------------+
```

### Sơ đồ kiến trúc (Mermaid)

```mermaid
flowchart LR
    Web["WebClient<br/>(:5000)"]
    Api["AppointmentApi<br/>(:5001)"]
    Worker["QueueWorker<br/>(BackgroundService)"]
    Notifier["NotificationService<br/>(:5002 + SignalR)"]
    Db[("SQLite<br/>clinicqueue.db")]
    Mq[["RabbitMQ<br/>(:5672 / UI :15672)"]]

    Web -- "REST API" --> Api
    Notifier -- "SignalR (/hubs/queue)" --> Web

    Api -- "EF Core" --> Db
    Worker -- "EF Core" --> Db

    Api -- "Publish: queue.number.request" --> Mq
    Api -- "Publish: clinic.queue.events" --> Mq
    Mq -- "Consume: queue.number.request" --> Worker
    Worker -- "Publish: queue.number.assigned" --> Mq
    Mq -- "Consume: notification.queue.events" --> Notifier
```

---

## 2. Cấu trúc dự án & Vai trò từng service

| Project / Thư mục | Cổng | Vai trò |
| --- | --- | --- |
| `src/ClinicQueue.Shared` | *(Library)* | Chứa domain models (`Doctor`, `TimeSlot`, `Appointment`, `AppointmentStatus`, `DoctorQueueState`), `ClinicDbContext` (EF Core SQLite), `SeedData`, DTOs, topology & message contracts RabbitMQ, `IRabbitMqPublisher` / `RabbitMqPublisher`. |
| `src/ClinicQueue.AppointmentApi` | `5001` | ASP.NET Core 8 Web API cung cấp REST endpoints cho bác sĩ, khung giờ, đặt/hủy/tra cứu lịch hẹn và xem/chuyển hàng đợi. Tự động tạo DB và seed 3 bác sĩ (*Nội khoa, Nhi khoa, Tim mạch*) cùng các khung giờ trong ngày. |
| `src/ClinicQueue.QueueWorker` | *(Worker)* | .NET 8 `BackgroundService` tiêu thụ `queue.number.request` với manual ACK (`autoAck: false`), dùng khóa theo bác sĩ để cấp số thứ tự tăng dần một cách nguyên tử, hỗ trợ idempotency (bỏ qua nếu đã cấp số hoặc đã hủy), sau đó phát `QueueNumberAssignedEvent`. |
| `src/ClinicQueue.NotificationService` | `5002` | ASP.NET Core 8 + SignalR Hub (`/hubs/queue`). Lắng nghe mọi sự kiện trên `clinic.queue.events` qua queue `notification.queue.events` và phát real-time tới đúng nhóm `doctor-{doctorId}` và `appointment-{appointmentId}`. |
| `src/ClinicQueue.WebClient` | `5000` | Web host tĩnh phục vụ giao diện HTML/CSS/JS tiếng Việt tại `wwwroot/` (không cần Node/npm). Tải SignalR client từ CDN và cho phép cấu hình URL API/Hub ở đầu `app.js`. |
| `deploy/` | — | Chứa các Dockerfile tối ưu theo từng service (`sdk:8.0` để build, `aspnet:8.0` / `runtime:8.0` để chạy). |

---

## 3. Luồng bất đồng bộ RabbitMQ & SignalR

### RabbitMQ Topology

| Thành phần | Tên | Loại / Ghi chú |
| --- | --- | --- |
| Work Queue | `queue.number.request` | Durable queue — nhận yêu cầu cấp số thứ tự từ `AppointmentApi`, xử lý bởi `QueueWorker`. |
| Events Exchange | `clinic.queue.events` | Durable **topic** exchange — phát các sự kiện thay đổi trạng thái hàng đợi. |
| Notification Queue | `notification.queue.events` | Durable queue — bind vào `clinic.queue.events` với routing key `#`, tiêu thụ bởi `NotificationService`. |

### Các Routing Keys & Message/Event Contracts

| Routing Key | Đích | Producer -> Consumer | Ý nghĩa |
| --- | --- | --- | --- |
| *(default exchange)* | `queue.number.request` | `AppointmentApi` -> `QueueWorker` | `QueueNumberRequestedMessage`: yêu cầu cấp số thứ tự cho lịch hẹn mới (`Pending`). |
| `queue.number.assigned` | `clinic.queue.events` | `QueueWorker` -> `NotificationService` | `QueueNumberAssignedEvent`: đã cấp `QueueNumber`, trạng thái chuyển sang `Queued`. |
| `queue.serving.changed` | `clinic.queue.events` | `AppointmentApi` -> `NotificationService` | `CurrentServingChangedEvent`: bác sĩ gọi số tiếp theo (`Serving` / `Completed`). |
| `appointment.cancelled` | `clinic.queue.events` | `AppointmentApi` -> `NotificationService` | `AppointmentCancelledEvent`: lịch hẹn đã bị hủy (`Cancelled`). |

### SignalR Hub & Events (`NotificationService`)

- **Hub URL**: `http://localhost:5002/hubs/queue`
- **Client-callable methods (tham gia / rời nhóm)**:
  - `JoinDoctorGroup(int doctorId)` / `LeaveDoctorGroup(int doctorId)` — group `doctor-{doctorId}`
  - `JoinAppointmentGroup(Guid appointmentId)` / `LeaveAppointmentGroup(Guid appointmentId)` — group `appointment-{appointmentId}`
- **Server-pushed events**:
  - `QueueNumberAssigned` — cập nhật số thứ tự vừa được cấp cho bệnh nhân và bảng chờ bác sĩ.
  - `ServingChanged` — cập nhật số đang phục vụ hiện tại khi gọi số tiếp theo.
  - `AppointmentCancelled` — loại bỏ hoặc đánh dấu hủy lịch hẹn trên bảng hàng đợi.

---

## 4. Danh sách API Endpoints

Base URL: `http://localhost:5001` (Swagger UI: `http://localhost:5001/swagger`)

| Phương thức | Endpoint | Mô tả |
| --- | --- | --- |
| `GET` | `/doctors` | Lấy danh sách bác sĩ đang hoạt động. |
| `GET` | `/doctors/{id}/slots` | Lấy danh sách khung giờ khám và số chỗ còn trống của bác sĩ. |
| `POST` | `/appointments` | Tạo lịch hẹn mới (`Pending`), tăng `BookedCount`, gửi `QueueNumberRequestedMessage` vào RabbitMQ và trả về HTTP `202`/`201`. |
| `GET` | `/appointments/{id}` | Tra cứu chi tiết một lịch hẹn theo `Guid`. |
| `DELETE` | `/appointments/{id}` | Hủy lịch hẹn (`Cancelled`), giảm `BookedCount` (nếu phù hợp) và phát `AppointmentCancelledEvent`. |
| `GET` | `/queues/{doctorId}` | Lấy trạng thái hàng đợi của bác sĩ: `CurrentServingNumber`, `LastIssuedNumber`, `TotalWaiting`, và danh sách lịch hẹn đang chờ/đang khám. |
| `POST` | `/queues/{doctorId}/next` | *(Mở rộng demo)* Chuyển lịch hẹn đang `Serving` sang `Completed`, đưa số `Queued` nhỏ nhất kế tiếp lên `Serving`, cập nhật `DoctorQueueState` và phát `CurrentServingChangedEvent`. |

Health endpoint của `NotificationService` (`http://localhost:5002`):

| Phương thức | Endpoint | Mô tả |
| --- | --- | --- |
| `GET` | `/health` | Kiểm tra trạng thái sống của `NotificationService`. |

---

## 5. Hướng dẫn chạy hệ thống

### Cách 1: Chạy bằng Docker Compose (Khuyến nghị)

Yêu cầu: đã cài Docker và Docker Compose.

```bash
docker compose up --build
```

Sau khi các container khởi động xong:
- **WebClient (Giao diện người dùng)**: `http://localhost:5000`
- **AppointmentApi & Swagger**: `http://localhost:5001/swagger`
- **NotificationService (SignalR Hub & Health)**: `http://localhost:5002/health` (`hub`: `/hubs/queue`)
- **RabbitMQ Management UI**: `http://localhost:15672` (tài khoản mặc định: `guest` / `guest`)

Dừng hệ thống:

```bash
docker compose down
```

Dừng và xóa luôn dữ liệu SQLite/RabbitMQ volumes:

```bash
docker compose down -v
```

> **Lưu ý về SQLite trong Docker**: `appointment-api` và `queue-worker` dùng chung named volume `clinicqueue_data` ánh xạ tới `/data/clinicqueue.db` để đảm bảo cả hai service đọc/ghi cùng một cơ sở dữ liệu.

### Cách 2: Chạy trực tiếp bằng `dotnet run`

Yêu cầu: .NET 8 SDK và một RabbitMQ broker đang chạy tại `localhost:5672` (ví dụ chạy riêng RabbitMQ bằng Docker: `docker run -d --name rabbitmq -p 5672:5672 -p 15672:15672 rabbitmq:3-management-alpine`).

1. Build toàn bộ solution:

```bash
dotnet build ClinicQueueSystem.sln
```

2. Mở 4 terminal riêng tại thư mục gốc repository và chạy lần lượt:

```bash
# Terminal 1 - AppointmentApi (port 5001)
dotnet run --project src/ClinicQueue.AppointmentApi

# Terminal 2 - QueueWorker
dotnet run --project src/ClinicQueue.QueueWorker

# Terminal 3 - NotificationService (port 5002)
dotnet run --project src/ClinicQueue.NotificationService

# Terminal 4 - WebClient (port 5000)
dotnet run --project src/ClinicQueue.WebClient
```

> Khi chạy local bằng `dotnet run`, đảm bảo `ConnectionStrings:DefaultConnection` của `AppointmentApi` và `QueueWorker` cùng trỏ tới **một đường dẫn file** `clinicqueue.db` duy nhất (có thể truyền qua biến môi trường `ConnectionStrings__DefaultConnection="Data Source=/duong/dan/chung/clinicqueue.db"`).

---

## 6. Kịch bản kiểm thử End-to-End (E2E)

1. **Mở nhiều tab để kiểm chứng Real-time**:
   - Mở `http://localhost:5000` ở **Tab A** (màn hình đặt lịch & tra cứu của bệnh nhân) và **Tab B** (bảng theo dõi hàng đợi của bác sĩ).
   - Ở Tab B, chọn một bác sĩ (ví dụ bác sĩ *Nội khoa*) và xác nhận huy hiệu SignalR ở trạng thái **Connected**.

2. **Đặt lịch khám**:
   - Ở Tab A, chọn cùng bác sĩ *Nội khoa*, chọn một khung giờ còn trống.
   - Nhập tên bệnh nhân, số điện thoại, ghi chú và nhấn **Đặt lịch**.
   - Kết quả trả về **Appointment ID** với trạng thái ban đầu `Pending`.

3. **Cấp số thứ tự bất đồng bộ (Async via RabbitMQ)**:
   - Quan sát trên Tab A và Tab B: `AppointmentApi` đẩy `QueueNumberRequestedMessage` vào `queue.number.request`.
   - `QueueWorker` xử lý message, cấp `QueueNumber` (ví dụ `#1`), đổi trạng thái thành `Queued` và phát `QueueNumberAssignedEvent`.
   - Không cần tải lại trang, Tab A tự động cập nhật `QueueNumber` + `Queued`, Tab B hiển thị thêm bệnh nhân mới trong danh sách chờ.

4. **Gọi số tiếp theo & cập nhật real-time**:
   - Trên Tab B, nhấn nút **Gọi số tiếp theo** (gọi `POST /queues/{doctorId}/next`).
   - `AppointmentApi` chuyển trạng thái lịch hẹn `#1` sang `Serving` và phát `CurrentServingChangedEvent`.
   - Tất cả các tab đang theo dõi bác sĩ đó lập tức cập nhật số **Đang phục vụ**.

5. **Đặt thêm & Hủy lịch**:
   - Đặt thêm lịch hẹn thứ 2 (được cấp số `#2`).
   - Sao chép `Appointment ID` của lịch hẹn `#2`, chuyển sang mục **Tra cứu & Hủy lịch hẹn**, tìm kiếm rồi nhấn **Hủy lịch** (`DELETE /appointments/{id}`).
   - Trạng thái chuyển sang `Cancelled`, số chỗ trống (`BookedCount`) được hoàn lại và bảng hàng đợi real-time trên Tab B tự động cập nhật loại bỏ lịch hẹn đã hủy.

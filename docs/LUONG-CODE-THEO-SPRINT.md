# Luồng code theo từng sprint (bản trọng tâm để trả lời thầy)

File này giải thích **code chạy thế nào** và **những dòng hay bị hỏi nghĩa là gì**.
Danh sách file cần đọc và đường dẫn demo: xem `docs/BAO-CAO-SPRINT.md`.

---

## 0. Luồng chung (sprint nào cũng vậy)

```
Trình duyệt  →  Program.cs (middleware)  →  Controller  →  Service  →  DbContext (EF Core)  →  SQL Server
                                                 ↓
                                        View (.cshtml) trả HTML
```

1. **Program.cs** chạy trước mọi request: gắn header bảo mật, kiểm tra đăng nhập (`UseAuthentication`), giới hạn số lần thử (`UseRateLimiter`), kiểm tra quyền (`UseAuthorization`), rồi chuyển request vào controller (`MapControllers`).
2. **Controller** nhận request theo địa chỉ ghi ở `[HttpGet("...")]` / `[HttpPost("...")]`, kiểm tra dữ liệu vào, gọi service.
3. **Service** chứa nghiệp vụ (luật của hệ thống), đọc/ghi DB qua `SafeLearnDbContext`.
4. **View** (Razor `.cshtml`) trộn dữ liệu vào HTML trả về trình duyệt.

### Những mẫu code gặp ở khắp nơi

| Code | Nghĩa |
|---|---|
| `async Task<IActionResult>` + `await` | Hàm bất đồng bộ: trong lúc chờ SQL trả lời, server phục vụ request khác. |
| `CancellationToken cancellationToken` | Người dùng đóng trang thì truy vấn SQL đang chạy được hủy, đỡ tốn tài nguyên. |
| `db.Lessons.Where(...).Select(...).ToListAsync()` | LINQ. EF Core **dịch thành câu SQL** `SELECT ... WHERE ...`, không phải tải hết bảng về rồi lọc. |
| `.AsNoTracking()` | Chỉ đọc, không theo dõi thay đổi → nhanh hơn. Dùng khi không sửa dữ liệu. |
| `db.X.Add(...)` rồi `await db.SaveChangesAsync()` | Thêm/sửa trong bộ nhớ, đến `SaveChanges` mới ghi xuống SQL (một giao dịch). |
| `if (Db is not { } db) return View("SqlOnly");` | Nếu app không có SQL (chế độ demo InMemory) thì báo trang này cần SQL; còn có thì gán vào biến `db`. |
| `return RedirectToAction(...)` sau POST | Mẫu **Post → Redirect → Get**: bấm F5 không gửi lại form lần 2. |
| `TempData["Info"] = "..."` | Thông báo sống qua đúng 1 lần chuyển trang (hiện banner xanh/đỏ). |
| `catch (DbUpdateException)` | Hai request cùng lúc (bấm 2 lần, 2 tab) đụng **ràng buộc UNIQUE** trong SQL → bắt lỗi và coi như đã xong, không để app sập. |
| `options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute())` | Mọi form POST phải có token chống CSRF (trang lạ không giả form gửi thay người dùng được). |
| `[EnableRateLimiting("account")]` | Giới hạn số lần POST theo IP trong một khoảng thời gian (chống dò mật khẩu/PIN). |
| `User.FindFirstValue(ClaimTypes.NameIdentifier)` | Lấy Id người đang đăng nhập từ cookie đăng nhập. |
| `... && item.ParentId == parentId` | Luôn lọc theo **chủ sở hữu** → phụ huynh A không xem/sửa được dữ liệu của phụ huynh B dù đoán đúng Id. |

---

## Sprint 1: Tài khoản và phân quyền (US-01 → US-10)

### Luồng đăng ký → đăng nhập
1. `POST /register` → `AccountController.Register`: `users.CreateAsync(user, password)` (Identity tự **băm** mật khẩu) → `AddToRoleAsync(user, "Parent")` → gửi mail xác minh (qua hàng đợi nền `AccountEmailQueue`).
2. Bấm link trong mail → email được xác nhận.
3. `POST /login` → `AccountController.Login` → `PasswordSignInAsync(..., lockoutOnFailure: true)` → đúng thì tạo cookie đăng nhập, chuyển về trang chủ theo vai trò (Admin/Parent).

### Dòng hay bị hỏi
```csharp
// Program.cs
options.SignIn.RequireConfirmedEmail = true;     // chưa xác minh email thì không đăng nhập được
options.Lockout.MaxFailedAccessAttempts = 5;     // sai 5 lần...
options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);  // ...khóa 5 phút
options.ValidationInterval = TimeSpan.Zero;      // mỗi request đều kiểm tra "security stamp"
```
- **Security stamp**: một chuỗi lưu trong DB. Đổi mật khẩu → stamp đổi → mọi cookie cũ (máy khác) hết hiệu lực ngay → bị đăng xuất.
- `DummyPasswordCheck(...)` trong `Login`: email không tồn tại vẫn tốn thời gian băm như thật → kẻ gian không đo thời gian để đoán email nào đã đăng ký.
- `AppSignInManager.CanSignInAsync`: `user.IsActive && ...` → admin khóa tài khoản (US-05) thì không đăng nhập được nữa.

### Phân quyền (US-04) và chế độ trẻ (US-09)
- `[Authorize(Roles = "Admin")]` / `"Parent"` trên controller → sai vai trò thì 403.
- Bé **không có tài khoản riêng**; bé học trên phiên đăng nhập của ba mẹ. Bé đang chọn lưu trong cookie `.SafeLearnKids.Kid`.
- `KidContext.CurrentAsync`: mỗi request đọc Id bé từ cookie rồi **kiểm tra lại trong DB** bé đó có thuộc phụ huynh này, còn hoạt động và đã có đồng ý dữ liệu không. Sửa cookie thành Id bé nhà khác → không tìm thấy → vô hiệu.
- `ChildModeFilter`: chạy trước mọi action. Đang ở chế độ trẻ mà vào trang phụ huynh → GET thì đưa về `/kids-home`, POST thì 403. Thoát chỉ qua `/kids-exit` (PIN/mật khẩu phụ huynh).

### Hồ sơ bé (US-06, 07), PIN (US-08), đồng ý dữ liệu (US-10)
```csharp
// ChildProfileService.CreateAsync
await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ...);
if (await db.ChildProfiles.CountAsync(...) >= MaxChildren) return ... "tối đa 4 hồ sơ";
```
- **Serializable**: 2 request tạo hồ sơ cùng lúc không thể cùng lọt qua giới hạn 4 bé.
- Tạo hồ sơ xong gọi `ChildConsent.GrantAsync` → ghi bảng `UserConsents` (Accepted). Rút đồng ý → `Revoked` → `KidContext` không cho bé vào học.
- `ChildPins.Verify`: PIN 4 số được băm bằng `PasswordHasher` (như mật khẩu). Sai → `PinFailedAttempts++`; đủ 5 lần → `PinLockedUntil = now + 5 phút` (khóa riêng bé đó).

---

## Sprint 2: Môn học và bài học (US-11 → US-16)

### Luồng
1. Admin tạo môn (`/admin-catalog/subjects/new`) → tạo bài (`/admin-lesson/new`) → thêm nội dung từng phần (`POST /admin-lesson/{id}/contents`): đoạn đọc, video, ảnh, PDF.
2. Đổi trạng thái (`POST /admin-lesson/{id}/status`): Nháp → Đã đăng → Lưu trữ.
3. Phụ huynh mở `/library` (`LibraryController`) chỉ thấy bài **đã đăng**.

### Dòng hay bị hỏi
```csharp
// CatalogController.SetStatus: chỉ cho chuyển trạng thái hợp lệ (máy trạng thái)
var allowed = lesson.Status switch
{
    LessonStatus.Draft     => new[] { InReview, Published, Archived },
    LessonStatus.Published => [Draft, Archived],
    ...
};
if (to is null || !allowed.Contains(to)) return Refuse(...);
```
```csharp
// LessonFileStorage.SaveAsync: kiểm tra file bằng NỘI DUNG, không tin tên/đuôi file
"Document" => bytes.AsSpan().StartsWith("%PDF-"u8) ? ".pdf" : null,   // PDF thật luôn bắt đầu bằng %PDF-
if (bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return ".jpg";        // "chữ ký" của JPG
var name = Guid.NewGuid().ToString("N") + extension;                  // tên file ngẫu nhiên, không dùng tên người dùng gửi
```
- Giới hạn 5 MB: `MaxBytes = 5 * 1024 * 1024` và `[RequestSizeLimit]` trên action.
- `Program.cs`: request vào `/uploads/lessons` mà chưa đăng nhập → 404 (file bài học không lộ ra ngoài).
- `LessonAccess`: 3 lớp bài. `OwnerParentId == null` = bài chuẩn của admin; `OwnerParentId == parentId` = bài của gia đình; `ShareStatus == "Approved"` = bài cộng đồng đã duyệt.
- `Expect(db, lesson, rowVersion)` → **khóa lạc quan**: 2 admin cùng sửa một bài, người lưu sau bị báo "bài vừa được sửa" thay vì ghi đè mất dữ liệu.

---

## Sprint 3: Nguồn nội dung an toàn (US-17 → US-22)

### Luồng
1. Admin thêm nguồn (link kênh/playlist/video YouTube) → `SourceUrl` đọc link ra Id.
2. Bấm **Đồng bộ** → đưa vào hàng đợi `SourceSyncQueue` (chạy nền, trang không phải chờ) → `SourceSyncService.SyncAsync` gọi YouTube lấy danh sách video → lưu bảng `SourceVideos`.
3. Bấm **Đánh giá** → `SourceAssessor.AssessAsync` chấm điểm nguồn → lưu `CurationSuggestions`.
4. Admin **duyệt** nguồn, duyệt/chặn từng video (`/admin-videos`). Phụ huynh có thể chặn nguồn cho riêng gia đình (`/sources`, US-21).

### Dòng hay bị hỏi
```csharp
// SourceSyncService.StoreAsync: video mới KHÔNG BAO GIỜ tự lên cho trẻ
Status = reason is null ? VideoStatus.Pending : VideoStatus.Blocked,
```
- Tiêu đề chứa từ khóa bị chặn, hoặc YouTube không cho nhúng → tự **Blocked**. Còn lại → **Pending** (chờ người duyệt).

```csharp
// SourceAssessor.Rules: bộ quy tắc minh bạch
var score = 60;                              // điểm khởi đầu
score += 10;   // nguồn YouTube (phát qua trình nhúng)    | score -= 10; // website
score -= 40;   // mỗi từ khóa bị chặn (tối đa 3)
score -= 25;   // mỗi từ ngữ không hợp với trẻ
score += 5 * friendly.Count;  // dấu hiệu nội dung học tập
score = Math.Clamp(score, 0, 100);
// ≥ 75: gợi ý duyệt ; < 50: gợi ý từ chối ; ở giữa: xem kỹ
```
- Có `Ai:ApiKey` thì gọi thêm AI (Claude/Gemini) đọc tên + 50 tiêu đề; AI lỗi/hết lượt → **quay về kết quả bộ quy tắc** (khối `catch`). Admin luôn là người quyết định.
- Khi bé xem (`LearnController.SectionsAsync`): video chỉ hiện nếu `Status == "Approved"`, nguồn vẫn được duyệt, **và gia đình không chặn nguồn đó**.
- Phát qua `youtube-nocookie.com` trong `<iframe sandbox=...>`: không cookie theo dõi, iframe bị giới hạn quyền.

---

## Sprint 4: Hoạt động học của trẻ (US-23 → US-28)

### Luồng bé học một bài
1. `/kids-picker` chọn bé (nhập PIN nếu có) → `/kids-home` thấy các môn/bài.
2. `GET /kids-lesson?id=..` → `LearnController.Lesson`:
   - `StartAsync`: lần đầu mở bài thì tạo dòng `LessonActivities` (Started); bài được giao chuyển sang InProgress.
   - `SectionsAsync`: lấy các phần của bài (đọc, video, ảnh, PDF). Video có câu hỏi giữa video được cắt thành nhiều phần (xem mục Bổ sung).
   - View hiện **một phần mỗi lần** như slide; các phần sau bị khóa.
3. Bấm "Con xong phần này rồi" → `POST /kids-lesson/{id}/next` → `Advance` tăng `ProgressPercent`.
4. Hết các phần → "Con học xong rồi" → `POST .../complete` → `Status = "Completed"`, bài giao → Completed, tính huy hiệu.

### Dòng hay bị hỏi
```csharp
// KidContext.Openable: bé được mở bài nào?
lesson.Status == Published && lesson.Subject.IsActive
&& ( (đúng lớp của bé && môn nằm trong các môn ba mẹ chọn)
     || bài được giao riêng cho bé )
```
```csharp
// Tiến độ lưu bằng %, đổi ra số phần đã xong
var done = (int)Math.Round(activity.ProgressPercent * sections / 100.0);
```
- Ví dụ bài 5 phần, xong 2 phần → lưu 40%. Mở lại trang → 40 × 5 / 100 = 2 → bé đang ở phần thứ 3.
- **Server tự đếm phần**: form "next" không gửi số phần, nên không sửa HTML để nhảy cóc được. Phần hiện tại là câu hỏi thì "next" bị từ chối (phải trả lời).
- Mọi action đều kiểm tra lại `Openable(...).AnyAsync(lesson => lesson.Id == id)` → bé gõ Id bài không được phép lên URL thì 404.
- Giao bài (US-24, `LibraryController.Assign`): chỉ giao cho bé của chính mình (`child.ParentId == parentId`); một bé chỉ có 1 bài giao đang mở cho mỗi bài học (index UNIQUE có lọc trong SQL).

---

## Sprint 5: Thời gian học và giám sát (US-29 → US-34)

### Luồng
1. Trang học có JS (`kids.js`) cứ **30 giây** gửi `POST /kids-lesson/{id}/heartbeat` (tab ẩn thì không gửi).
2. `LearnController.Heartbeat` → `StudyTimeService.AddAsync` cộng giây vào `DailyUsages` (tổng hôm nay) và `LearningSessions` (phiên học).
3. `StudyTimeService.StatusAsync` so sánh với giới hạn → trả JSON `{ left, allowed, breakDue }`; hết giờ thì JS chuyển sang `/kids-time-up`.
4. Mọi trang học gọi `GateAsync` trước: hết giờ hoặc ngoài khung giờ → chuyển `/kids-time-up`.
5. Bé xin thêm giờ → `TimeExtensionRequests` (Pending) + thông báo cho ba mẹ → ba mẹ duyệt ở `/time` (`TimeLimitsController.Decide`).

### Dòng hay bị hỏi
```csharp
seconds = Math.Clamp(seconds, 0, StudyTimeService.MaxReportSeconds);  // tối đa 60 giây mỗi lần báo
```
- **Không tin số giây trình duyệt gửi**: dù sửa JS gửi 99999 thì server chỉ cộng tối đa 60 giây.

```csharp
var limit = policy?.Override ?? policy?.DailyMinutes ?? DefaultDailyMinutes;
```
- Toán tử `??`: ưu tiên giới hạn riêng của thứ hôm nay → nếu không có thì giới hạn mỗi ngày → không cài gì thì mặc định 60 phút.

```csharp
if (session is not null && now - session.LastHeartbeatAt > SessionGap) { session.EndedAt = ...; }  // im lặng > 5 phút = bé đã rời đi
```
```csharp
// Duyệt xin thêm giờ: 2 thiết bị cùng bấm
db.Entry(request).Property(item => item.RowVersion).OriginalValue = ...;
catch (DbUpdateConcurrencyException) → "Yêu cầu này vừa được trả lời ở nơi khác."
```
- Báo cáo nội dung (US-33, 34): bé bấm "Bài này có gì lạ?" → `ContentReports` + thông báo ba mẹ → admin xử lý ở `/admin-reports`.

---

## Sprint 6: Câu hỏi và bài tập (US-35 → US-40)

### Luồng
1. Admin tạo câu hỏi (`POST /admin-questions/new`): nội dung, 2–4 đáp án, chọn **1 đáp án đúng** (nút tròn), độ khó, giải thích.
2. Gom câu hỏi thành **quiz** (`/admin-quizzes/new`), đặt điểm đạt, thời gian, trộn câu.
3. Phụ huynh giao quiz có hạn nộp (US-37).
4. Bé làm `GET /kids-quiz?id=..` → tạo `QuizAttempts` (lượt làm) → nộp `POST /kids-quiz/{attemptId}/submit` → `QuizService.GradeAsync` chấm → trang kết quả có đáp án đúng và giải thích.

### Dòng hay bị hỏi
```csharp
// Lưu đáp án: IsCorrect = đáp án ở vị trí admin chọn
QuestionOptions = options.Select((text, index) => new QuestionOption { Text = text, IsCorrect = index == model.Correct, ... })
```
```csharp
// QuizService.GradeAsync: chấm trên SERVER
int? selected = chosen.TryGetValue(questionId, out var pick) && question.Options.Any(o => o.Id == pick) ? pick : null;
var right = selected is { } id && question.Options.First(o => o.Id == id).IsCorrect;
attempt.ScorePercent = Math.Round(earned * 100m / total, 2);
attempt.Passed = attempt.ScorePercent >= passPercent;
```
- Trình duyệt chỉ gửi "câu q12 chọn đáp án 45". **Đáp án đúng không bao giờ gửi xuống trang làm bài**, nên xem mã nguồn trang cũng không biết đáp án.
- Đáp án gửi lên không thuộc câu hỏi đó → coi như chưa trả lời.
- Hết giờ (`TimeLimitSec` + vài giây ân hạn) mới nộp → `discard: true` → bài nộp muộn không được tính câu trả lời.
- Trộn câu: `new Random((int)(attemptId % int.MaxValue))` → **cùng một lượt làm luôn ra cùng thứ tự** (tải lại trang không bị đảo).
- AI gợi ý câu hỏi (US-40): câu do AI tạo luôn `Status = QuestionStatus.InReview` → admin duyệt rồi mới dùng được.

---

## Sprint 7: Tiến độ (US-41 → US-46)

### Luồng
Sau mỗi lần bé học (heartbeat có giây, hoàn thành bài, nộp quiz) → `ProgressService.AfterStudyAsync`:
1. `TouchStreakAsync`: cập nhật chuỗi ngày học (US-44).
2. `RefreshSubjectsAsync`: tiến độ theo môn (US-41).
3. `AdvancePathsAsync`: bước tiếp theo của lộ trình (US-42).
4. `AwardAsync`: trao huy hiệu mới + thông báo ba mẹ (US-43).

### Dòng hay bị hỏi
```csharp
// Chuỗi ngày: học hôm qua thì +1, bỏ một ngày thì về 1
if (streak.LastActiveDate >= today) return;   // hôm nay đã tính rồi
streak.CurrentDays = streak.LastActiveDate == today.AddDays(-1) ? streak.CurrentDays + 1 : 1;
streak.LongestDays = Math.Max(streak.LongestDays, streak.CurrentDays);
```
```csharp
// Huy hiệu: 4 loại tiêu chí, so "số hiện có" với "ngưỡng"
[LessonsCompleted] = số bài đã hoàn thành,
[StreakDays]       = chuỗi ngày dài nhất,
[QuizPerfect]      = số quiz đạt 100%,
[MinutesTotal]     = tổng phút học
var fresh = badges.Where(b => !b.Earned && b.Current >= b.Threshold);   // đủ điều kiện mà chưa có → trao
```
- Ôn câu sai (US-46, `ReviewAsync`): lấy những câu mà **lần trả lời gần nhất** của bé là sai → `/kids-review`; `ReviewLessonsAsync` gợi ý bài nên học lại.
- Mục tiêu tuần (US-45, `WeekAsync`): đếm bài xong và phút học từ thứ Hai.

---

## Sprint 8: Thống kê, thông báo, dữ liệu (US-47 → US-52)

### Luồng tác vụ nền
`DailyJobs` là `BackgroundService` (đăng ký ở `Program.cs`), mỗi **60 phút** chạy `RunOnceAsync`:
1. `MetricsAsync`: mỗi ngày đã qua ghi một dòng `SystemMetricsDaily` (phụ huynh hoạt động, bé học, tổng phút, bài xong...) → admin xem ở `/admin-home`, `/admin-stats` (US-48, 49).
2. `WeeklyReportsAsync`: bé nào chưa có báo cáo tuần trước → tính và lưu `WeeklyReports` → thông báo + email cho ba mẹ (US-47).

### Dòng hay bị hỏi
```csharp
using var timer = new PeriodicTimer(TimeSpan.FromMinutes(60));
do { await RunOnceAsync(stoppingToken); } while (await timer.WaitForNextTickAsync(stoppingToken));
```
- **Chỉ làm phần còn thiếu** (`if (done.Contains(day)) continue;`, `!child.WeeklyReports.Any(...)`) → khởi động lại app hay chạy 2 máy chủ cũng không tạo trùng.

```csharp
// NotificationWriter.AddAsync: tôn trọng cài đặt của ba mẹ (US-50)
if (type is "TimeRequest" or "ContentReport") { ... if (wanted == false) return; }
```
- Nhật ký (US-51): đăng nhập ghi `LoginHistories`, thao tác admin ghi `AuditLogs` (qua `AccountActivityLog`) → `/admin-audit`.
- Xuất dữ liệu bé (US-52, `ChildDataExport.BuildAsync`): gom mọi bảng liên quan đến bé (bài học, quiz, thời gian, tìm kiếm, huy hiệu, đồng ý...) thành **1 file JSON** để tải về.
- Xóa dữ liệu bé: phụ huynh **gõ đúng tên bé** để xác nhận → tạo `DataRequests` (Pending) → admin xử lý ở `/admin-data-requests`; trước khi xử lý ba mẹ có thể hủy.

---

## CRUD hay gặp (đọc cái này trước nếu chưa quen)

### CRUD là gì, nằm ở đâu trong code
CRUD = 4 thao tác cơ bản với một loại dữ liệu: **C**reate (thêm), **R**ead (xem), **U**pdate (sửa), **D**elete (xóa).
Trong dự án này **không có file tên "CRUD"**. Muốn tìm thì tìm theo **địa chỉ (route)** ghi trong `[HttpGet("...")]` / `[HttpPost("...")]` ở controller. Quy ước đặt tên giống nhau ở mọi nơi:

| Thao tác | Địa chỉ | GET / POST | Hàm trong controller | Lệnh ghi DB |
|---|---|---|---|---|
| Xem danh sách (R) | `/admin-users` | GET | `Index` | `Where(...).Skip().Take().ToListAsync()` |
| Xem chi tiết (R) | `/admin-users/{id}` | GET | `Details` | `FirstOrDefaultAsync(x => x.Id == id)` |
| Mở form thêm (C) | `/admin-users/new` | GET | `Create()` | (chưa ghi gì, chỉ trả form trống) |
| Lưu form thêm (C) | `/admin-users/new` | POST | `Create(model)` | `Add(...)` + `SaveChangesAsync()` |
| Mở form sửa (U) | `/admin-users/{id}/edit` | GET | `Edit(id)` | đọc dữ liệu cũ đổ vào form |
| Lưu form sửa (U) | `/admin-users/{id}/edit` | POST | `Edit(id, model)` | đổi thuộc tính + `SaveChangesAsync()` |
| Xóa (D) | `/admin-users/{id}/delete` | **POST** | `Delete(id)` | `Remove(...)` + `SaveChangesAsync()` |

- Cùng một địa chỉ có **2 hàm cùng tên**: bản GET để *hiện form*, bản POST để *nhận form*. C# phân biệt nhờ tham số khác nhau (overload).
- Form thêm và form sửa **dùng chung một view** (`Form.cshtml`, `SubjectForm.cshtml`...). View biết đang thêm hay sửa nhờ `Model.Id`: `null` là thêm, có giá trị là sửa.
- **Xóa luôn là POST, không bao giờ là GET.** Nếu xóa bằng GET thì chỉ cần một đường link (hoặc trình duyệt tự tải trước link) là mất dữ liệu; POST thì bắt buộc có token chống CSRF.
- Nút xóa có `data-confirm="..."` → hiện hộp "Bạn chắc chứ?" trước khi gửi.

### Bảng tra nhanh: CRUD nào nằm ở file nào

| Dữ liệu | Ai làm | File controller | Địa chỉ chính |
|---|---|---|---|
| Tài khoản người dùng | Admin | `Areas/Admin/Controllers/UsersController.cs` | `/admin-users`, `/new`, `/{id}`, `/{id}/edit`, `/{id}/delete` |
| Môn học | Admin | `Areas/Admin/Controllers/CatalogController.cs` | `/admin-catalog`, `/admin-catalog/subjects/new`, `/{id}/edit`, `/{id}/delete` |
| Bài học + nội dung | Admin | `CatalogController.cs` | `/admin-lesson/new`, `/admin-lesson/{id}` (xem + sửa), `/{id}/delete`, `/{id}/contents` |
| Câu hỏi, quiz | Admin | `Areas/Admin/Controllers/QuestionsController.cs` | `/admin-questions`, `/new`, `/{id}` (GET xem, POST sửa), `/{id}/delete`; tương tự `/admin-quizzes` |
| Nguồn video | Admin | `Areas/Admin/Controllers/CurationController.cs` | `/admin-sources/new`, `/{id}/edit`, `/{id}/delete` |
| Huy hiệu, lộ trình | Admin | `Areas/Admin/Controllers/AchievementsController.cs` | `/admin-badges/new`, `/admin-paths/new`, `.../delete` |
| Hồ sơ bé | Phụ huynh | `Areas/Parent/Controllers/ChildrenController.cs` + `Services/ChildProfileService.cs` | `/profiles`, `POST /children`, `POST /children/{id}`, `POST /children/{id}/delete` |
| Bài học của gia đình | Phụ huynh | `Areas/Parent/Controllers/FamilyLessonsController.cs` | `/family-lessons/new`, `/{id}/delete` ... |

> Mẹo tìm: trong VS Code bấm `Ctrl+Shift+F`, gõ địa chỉ thấy trên thanh trình duyệt (ví dụ `admin-users/new`) → ra ngay hàm xử lý.

---

### CRUD tài khoản người dùng (Admin, US-04/05) — `UsersController.cs`

Màn hình: đăng nhập admin → menu **Người dùng** (`/admin-users`).
View: `Areas/Admin/Views/Users/` gồm `Index.cshtml` (danh sách), `Details.cshtml` (chi tiết + các nút khóa/xóa/đổi vai trò), `Form.cshtml` (dùng chung cho thêm và sửa).

Đầu file:
```csharp
[Area("Admin")]
[Authorize(Roles = "Admin")]          // chỉ Admin vào được cả controller này
public class UsersController(
    UserManager<ApplicationUser> users, // "bộ quản lý tài khoản" của ASP.NET Identity
    ApplicationDbContext db,            // DB chứa bảng tài khoản (AspNetUsers, AspNetRoles...)
    ...
```
- Đây là cú pháp **primary constructor** (C# 12): các tham số trong ngoặc được ASP.NET tự **tiêm vào** (Dependency Injection, đăng ký ở `Program.cs`), dùng được trong mọi hàm của class.
- **Vì sao dùng `UserManager` chứ không `db.Users.Add(...)`?** `UserManager` tự lo những việc mà tự viết dễ sai: băm mật khẩu, chuẩn hóa email (viết hoa/thường), tạo security stamp, kiểm tra trùng email, gán vai trò.

#### R — Xem danh sách: `Index` (GET `/admin-users`)
```csharp
var matching = await Filter(q, status, role).CountAsync(...);                 // đếm số dòng khớp bộ lọc
var totalPages = Math.Max(1, (int)Math.Ceiling(matching / (double)PageSize)); // PageSize = 10
page = Math.Clamp(page, 1, totalPages);                                       // gõ ?page=999 thì về trang cuối
var pageUsers = await Filter(q, status, role)
    .OrderByDescending(user => user.CreatedAt)   // mới tạo lên đầu
    .Skip((page - 1) * PageSize).Take(PageSize)  // phân trang: bỏ qua các trang trước, lấy 10 dòng
    .ToListAsync(...);
```
- `q` (ô tìm kiếm), `status`, `role`, `page` lấy từ **query string** trên URL: `/admin-users?q=an&status=Locked&page=2`. ASP.NET tự gán vào tham số cùng tên (model binding).
- `Filter(...)` (cuối file) chỉ **ghép điều kiện** vào `IQueryable`, chưa chạy SQL. Đến `CountAsync` / `ToListAsync` mới thành một câu `SELECT ... WHERE ... OFFSET ... FETCH` gửi xuống SQL.
  - Tìm theo tên/email: `user.Email!.Contains(term) || user.FullName!.Contains(term)` → SQL `LIKE '%term%'`.
  - Trạng thái **Locked** = bị admin khóa (`!IsActive`) **hoặc** đang bị khóa tạm do sai mật khẩu 5 lần (`LockoutEnd > now`). **Pending** = chưa xác minh email. **Active** = còn lại.
- `ToRowsAsync(...)`: lấy thêm vai trò và số bé của **chỉ 10 người trên trang đó** (một câu truy vấn cho cả trang, không phải mỗi người một câu → tránh lỗi "N+1 query").
- `Export` (GET `/admin-users/export`): cùng bộ lọc nhưng xuất file CSV. `CsvCell` thêm dấu `'` trước ô bắt đầu bằng `= + - @` → mở bằng Excel không bị chạy như công thức (chống **CSV injection**).

#### R — Xem chi tiết: `Details` (GET `/admin-users/{id}`)
```csharp
var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id, ...);
if (user is null) return NotFound();   // Id không tồn tại → 404
```
- Lấy thêm: danh sách bé (nếu là phụ huynh), 10 lần đăng nhập gần nhất (`LoginHistories`), 10 thao tác admin gần nhất với tài khoản này (`AuditLogs`).
- `services.GetService<SafeLearnDbContext>() is { } business`: DB nghiệp vụ có thể không có (chế độ demo) → không có thì bỏ qua các bảng đó thay vì báo lỗi.

#### C — Thêm tài khoản: `Create` (GET + POST `/admin-users/new`)
GET chỉ trả form trống: `View("Form", new AdminUserFormViewModel())`.

POST nhận form:
```csharp
model.Id = null;                                                   // ép là "thêm mới", không tin Id gửi lên
if (!ManagedRoles.Contains(model.Role)) ModelState.AddModelError(...);   // chỉ "Parent" hoặc "Admin"
if (ModelState.IsValid && await users.FindByEmailAsync(address) is not null) ModelState.AddModelError(..., EmailTaken);
if (!ModelState.IsValid) return View("Form", model);              // có lỗi → hiện lại form kèm lỗi, giữ nguyên chữ đã gõ
```
- **Kiểm tra dữ liệu 2 lớp**:
  1. Attribute trên model (`Models/AdminUserViewModels.cs`): `[Required]`, `[EmailAddress]`, `[StringLength(100, MinimumLength = 2)]`. ASP.NET tự kiểm tra khi nhận form, kết quả nằm trong `ModelState`.
  2. Kiểm tra thêm trong controller: vai trò hợp lệ, tên sau khi `Trim()` vẫn ≥ 2 ký tự, email chưa ai dùng.
- `ModelState.AddModelError(nameof(model.Email), "...")` → lỗi hiện **ngay dưới ô Email** (thẻ `asp-validation-for` trong view).

```csharp
var user = new ApplicationUser { UserName = address, Email = address, FullName = fullName };
await using var transaction = ... BeginTransactionAsync(...);
var result = await users.CreateAsync(user);                       // KHÔNG truyền mật khẩu
if (result.Succeeded) result = await users.AddToRoleAsync(user, model.Role);
if (!result.Succeeded) { ...; return View("Form", model); }       // thoát mà chưa Commit → tự rollback
await transaction.CommitAsync(...);
```
- **Transaction**: tạo tài khoản và gán vai trò là 2 lệnh ghi. Nếu lệnh 2 lỗi mà lệnh 1 đã ghi thì có "tài khoản không vai trò". Gói trong transaction: hoặc cả hai thành công, hoặc không có gì. `await using` → ra khỏi khối mà chưa `Commit` thì tự **rollback**.
- **Admin không đặt mật khẩu hộ người dùng.** Tạo xong gọi `email.SendInvitationAsync(user)` → người dùng nhận mail, bấm link tự đặt mật khẩu. Admin không bao giờ biết mật khẩu của ai.
- `catch (DbUpdateException)`: 2 admin cùng tạo một email trong cùng lúc, cả hai đều qua bước kiểm tra `FindByEmailAsync` → SQL có chỉ mục UNIQUE trên email chặn người thứ hai → bắt lỗi, báo "Email này đã có tài khoản" thay vì sập trang.
- Xong thì `FinishAsync(...)`: ghi nhật ký `AuditLogs` ("CreateUser"), đặt `TempData["Info"]`, rồi **Redirect** sang trang chi tiết (mẫu Post → Redirect → Get).

#### U — Sửa tài khoản: `Edit` (GET + POST `/admin-users/{id}/edit`)
GET: tìm user theo id (`users.FindByIdAsync(id)`), không có → 404, có → đổ tên/email/ảnh vào form.

POST — những dòng hay bị hỏi:
```csharp
var emailChanged = !string.Equals(address, user.Email, StringComparison.OrdinalIgnoreCase);
if (emailChanged && model.IsSelf) ModelState.AddModelError(..., "Bạn không thể tự đổi email của mình tại đây.");
```
- Đổi email làm email **chưa xác minh** lại → nếu admin tự đổi email của mình sẽ tự khóa mình ngoài hệ thống. Nên chặn.

```csharp
result = emailChanged ? await users.SetUserNameAsync(user, address) : await users.UpdateAsync(user);
if (result.Succeeded && emailChanged) result = await users.SetEmailAsync(user, address);
```
- Dự án dùng **email làm tên đăng nhập**, nên đổi email phải đổi cả `UserName`.
- `SetEmailAsync` tự đặt `EmailConfirmed = false` và đổi security stamp → người đó bị đăng xuất khỏi mọi máy, phải xác minh địa chỉ mới (hệ thống gửi lại mail qua `SendAccessEmailAsync`).
- Ảnh đại diện: `avatars.AcceptsAsync(file)` kiểm tra file là ảnh thật (đọc nội dung, giới hạn dung lượng) trước khi lưu. `[RequestSizeLimit(...)]` chặn file quá lớn ngay từ đầu.

#### D — Xóa tài khoản: `Delete` (POST `/admin-users/{id}/delete`)
```csharp
if (id == ActorId) return Refuse(id, "Bạn không thể tự xóa tài khoản của mình.");   // luôn còn ít nhất 1 admin
if (... business.ChildProfiles.AnyAsync(child => child.ParentId == id ...)) return Refuse(id, InUse);
...
if (!(await users.DeleteAsync(user)).Succeeded) return Refuse(id, SaveFailed);
```
- `ActorId` = Id của admin đang đăng nhập (`users.GetUserId(User)`).
- **Phụ huynh đã có hồ sơ bé thì không cho xóa.** Dữ liệu của trẻ phải xóa theo quy trình bảo vệ dữ liệu (phụ huynh gửi yêu cầu, US-52), không được mất chỉ vì admin bấm một nút. Thay vào đó admin dùng **Khóa**.
- `catch (DbUpdateException)`: tài khoản còn được bảng khác tham chiếu (khóa ngoại: bài học cộng đồng, đánh giá...) → SQL từ chối xóa → báo "không xóa được, hãy khóa".
- Xóa xong: xóa file ảnh đại diện, xóa lịch sử đăng nhập của người đó, ghi nhật ký "DeleteUser".

#### "Xóa mềm": Khóa / Mở khóa (POST `/{id}/lock`, `/{id}/unlock`)
```csharp
user.IsActive = false;
await users.UpdateSecurityStampAsync(user);   // đổi stamp → mọi cookie đăng nhập cũ hết hiệu lực ngay
```
- Khóa **không xóa dữ liệu**, chỉ đặt cờ `IsActive = false`. `AppSignInManager.CanSignInAsync` kiểm tra cờ này → không đăng nhập được nữa. Mở khóa đặt lại `IsActive = true`, xóa `LockoutEnd` và số lần sai.
- Đây là cách làm phổ biến: **xóa thật (hard delete)** chỉ khi không còn dữ liệu liên quan; còn lại dùng **xóa mềm (soft delete)** để giữ lịch sử.

#### Đổi vai trò: `SetRole` (POST `/{id}/role`)
- Bỏ hết vai trò cũ → thêm vai trò mới → đổi security stamp, tất cả trong một transaction.
- Đổi stamp vì **vai trò được lưu trong cookie**: không đăng xuất thì người bị hạ từ Admin xuống Parent vẫn giữ quyền Admin tới khi cookie hết hạn.
- Chỉ cấp Admin cho tài khoản đang hoạt động và đã xác minh email; không được tự đổi vai trò của mình.

#### 2 hàm phụ dùng ở cuối hầu hết các hành động
```csharp
FinishAsync(id, result, "LockUser", "Đã khóa ...")  // thành công: ghi AuditLogs + TempData["Info"] + về trang chi tiết
Refuse(id, "Bạn không thể ...")                     // từ chối: TempData["Error"] + về trang chi tiết (banner đỏ)
```

---

### CRUD hồ sơ bé (Phụ huynh, US-06/07) — kiểu khác: gọi bằng JavaScript, trả JSON
`ChildrenController.cs` rất ngắn vì mọi nghiệp vụ nằm trong `Services/ChildProfileService.cs`:
```csharp
[HttpPost("children")]                                   // C: thêm bé
public async Task<IActionResult> Create([FromBody] ChildProfileInput input, ...) =>
    ModelState.IsValid ? Respond(await children.CreateAsync(ParentId, input, ...)) : Invalid();
[HttpPost("children/{id:int}")]                          // U: sửa bé
[HttpPost("children/{id:int}/delete")]                   // D: xóa bé
```
- `[FromBody]`: dữ liệu gửi lên là **JSON** (JS trên trang `/profiles`, file `wwwroot/js/parent.js`, gọi `S.api('/children', {...})`; `S.api` trong `store.js` bọc `fetch`), không phải form HTML. Trang không tải lại, chỉ cập nhật thẻ của bé.
- `Respond(...)` đổi kết quả thành mã HTTP: không thấy → **404**, vi phạm luật → **409 Conflict** + `{ error: "..." }`, thành công → JSON của bé (hoặc **204** khi xóa).
- `{id:int}` trong route: Id phải là số, gõ chữ thì 404 luôn.
- R (xem): `ForParentAsync(parentId)` lấy các bé `child.ParentId == parentId && child.IsActive`.
- Mọi thao tác đều lọc `item.ParentId == parentId` → phụ huynh A gửi Id bé của nhà B cũng không thấy (404).
- Luật nghiệp vụ: tối đa **4** bé (`MaxChildren`, kiểm tra trong transaction Serializable), tên bé không trùng trong một gia đình, cần ít nhất 1 môn, năm sinh hợp lệ, **phải giữ ít nhất 1 hồ sơ** (`children.Count < 2` thì không cho xóa).
- Xóa bé: SQL tự xóa dây chuyền (cascade) dữ liệu học của bé; riêng bảng đồng ý `UserConsents` xóa bằng code.

### CRUD môn học (Admin, US-11) — `CatalogController.cs`
- Mẫu giống hệt User: `CreateSubject` / `EditSubject` (GET + POST, chung view `SubjectForm`), `DeleteSubject` (POST).
- Không dùng `UserManager` mà dùng thẳng EF: `db.Subjects.Add(subject)` → `SaveAsync(db)`; xóa là `db.Subjects.Remove(subject)`.
- **Mã môn không sửa được** (`model.Code = subject.Code`): hồ sơ bé và các trang tham chiếu môn bằng mã này.
- Không bỏ được một lớp nếu lớp đó đã có bài học của môn.
- Môn đã có bài học / đang được bé học → **không xóa**, thay vào đó bỏ chọn "Đang dùng" (`IsActive = false`, xóa mềm) để ẩn môn.

### Câu hỏi hay gặp về CRUD
1. **Sao Create/Edit có 2 hàm trùng tên?** Một hàm GET hiện form, một hàm POST nhận form. Cùng địa chỉ, khác phương thức HTTP.
2. **Sửa trong EF Core sao không thấy lệnh `Update`?** Lấy entity bằng `FirstOrDefaultAsync` (có tracking) rồi gán thuộc tính mới; EF tự phát hiện thay đổi, `SaveChangesAsync()` sinh câu `UPDATE`. (`AsNoTracking()` chỉ dùng cho trang chỉ đọc.)
3. **Validate ở đâu?** Attribute trên ViewModel (`[Required]`, `[StringLength]`...) + kiểm tra thêm trong controller/service + ràng buộc UNIQUE trong SQL làm chốt cuối.
4. **Sao không xóa luôn mà "khóa"/"ẩn"?** Giữ lịch sử và dữ liệu của trẻ; xóa thật chỉ khi không còn gì tham chiếu.
5. **Sao nhận model từ form mà vẫn gán `model.Id = id` / `model.Id = null`?** Không tin dữ liệu trình duyệt gửi: Id lấy từ URL đã kiểm tra, không lấy từ ô ẩn trong form (người dùng sửa được).

---

## Bổ sung theo góp ý giảng viên

### Câu hỏi trắc nghiệm giữa video
**Soạn:** admin/phụ huynh mở video trong bài → phát tới chỗ muốn hỏi → "Lấy thời điểm đang phát" → chọn câu hỏi đã duyệt → "Đặt câu hỏi" (`VideoCheckpointService.AddAsync` kiểm tra: đúng định dạng thời gian, trước khi video hết, tối đa 8 câu/video, hai câu cách nhau ≥ 10 giây, câu hỏi có đúng 1 đáp án đúng).

**Bé học:** `VideoCheckpointService.Split` cắt 1 video thành các phần:
```
video 0:00–0:20  →  câu hỏi 1  →  video 0:20–1:00  →  câu hỏi 2  →  video 1:00–hết
```
```csharp
yield return video with { StartSec = start, EndSec = end };          // một đoạn video
yield return new LibraryContent("Checkpoint", "Câu hỏi nhanh", ...);   // một câu hỏi
```
- Đoạn video nhúng với `start=` của YouTube. **Không dùng `end=`** vì YouTube nhảy tới cuối cả video. Thay vào đó `wwwroot/js/kid-video.js` dùng YouTube IFrame API, cứ 0,25 giây đọc thời điểm đang phát, tới `data-end` thì dừng và tự gửi "Con xong phần này rồi" → câu hỏi hiện ra.
- Chống tua: JS nhớ chỗ xa nhất đã xem, tua vượt > 2 giây thì kéo về; tốc độ luôn 1x; nút "Con xong phần này rồi" khóa tới khi xem hết đoạn.
- Trả lời (`LearnController.Answer`): server kiểm tra đáp án có thuộc câu hỏi và `IsCorrect`. Đúng → `Advance` → "Đúng rồi!" và đoạn video tiếp theo. Sai → hiện đáp án đúng + giải thích, cho **Thử lại** hoặc **Bỏ qua** (`Skip` chỉ chấp nhận khi bé đã trả lời sai thật).

### Trợ lý AI cho phụ huynh
Thứ tự dùng AI: **key riêng của phụ huynh** (mã hóa bằng Data Protection trước khi lưu) → **lượt AI trên key hệ thống** (tặng 5 lượt, mua thêm gói) → **bộ gợi ý cục bộ** (không cần mạng). Lượt được trừ trước khi gọi AI và hoàn lại nếu gọi lỗi (`ParentAiService`).

---

## 5 câu "tại sao" hay gặp, trả lời ngắn

1. **Tại sao chấm điểm/đếm giờ ở server?** Trình duyệt do người dùng kiểm soát, sửa được JS và HTML. Server là nơi duy nhất đáng tin.
2. **Tại sao lúc nào cũng lọc `ParentId == ...`?** Để chống xem dữ liệu nhà khác bằng cách đổi Id trên URL (lỗi IDOR).
3. **Tại sao có nhiều `catch (DbUpdateException)`?** Bấm 2 lần / mở 2 tab gây 2 request cùng lúc; SQL có ràng buộc UNIQUE chặn bản ghi trùng, code bắt lỗi đó và coi như thao tác đã xong.
4. **Tại sao video mới mặc định "Chờ duyệt"?** Hệ thống cho trẻ em: không có gì tự động tới tay trẻ khi chưa có người lớn duyệt (kể cả câu hỏi do AI soạn).
5. **Tại sao dùng `IQueryable` + `Where` thay vì lấy hết rồi lọc?** EF Core dịch thành SQL, chỉ những dòng cần thiết được tải về → nhanh và nhẹ.

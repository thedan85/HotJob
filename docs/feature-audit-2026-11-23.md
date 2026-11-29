# Đánh giá độ phủ chức năng HotJob

Ngày: 2026-11-23

## Kết luận

Dự án **chưa có đủ** toàn bộ danh sách chức năng yêu cầu.

Phần lõi đã hoàn thiện tương đối tốt:

- Candidate: tài khoản, CV thủ công, tìm việc, apply/withdraw, saved jobs, company review, premium, match score.
- Employer: công ty, thành viên, đăng tin theo gói, ATS, lịch phỏng vấn, thông báo sự kiện.
- ATS: state machine, lịch sử trạng thái, job hết hạn tự động.
- Billing: VNPay cho employer plan, featured job, candidate premium.

Các khoảng trống lớn:

- Admin back-office còn thiếu nhiều chức năng quản trị.
- Upload CV chưa bóc tách Education/Skills/Experience.
- Thông báo chưa realtime.

Các khoảng trống employer từng ghi nhận ở bản này (CV snapshot và thông báo sửa/hủy lịch) đã hoàn thiện ngày 2026-11-25; xem mục III.

Đã chạy:

```powershell
dotnet test ..\hotjob.slnx --nologo -v q
```

Kết quả ban đầu: **443/443 test pass**. Sau khi bổ sung chức năng employer: **451/451 test pass** (2026-11-25).

Lưu ý: chưa chạy kiểm thử E2E trên trình duyệt. Kết luận dựa trên đọc code, cấu trúc dữ liệu và test hiện có.

---

## I. Chức năng Admin

| Trạng thái | Chức năng | Ghi chú |
|---|---|---|
| CÓ | Liệt kê công ty theo filter Pending/Approved/Rejected | `CompanyAdminService.ListAsync` lọc status + tìm tên/ngành/địa điểm, Pending lên trước; `/admin/companies?status=Pending` mở từ dashboard. |
| CÓ | Xem chi tiết công ty | `/admin/companies/{id}` (`GetOverviewAsync`): hồ sơ, plan/quota, thành viên, job theo trạng thái, review + điểm TB, lịch sử duyệt; duyệt/từ chối/tạm ngưng ngay trên trang. |
| CÓ | Duyệt công ty | `AdminCompanies.razor`, `CompanyAdminService.ApproveAsync/RejectAsync`; ghi audit log và gửi notification `CompanyReview` cho employer Active (Reject kèm lý do). Employer có inbox `/notifications` + badge NavMenu (2026-11-26). |
| CÓ | Từ chối công ty + lý do | Lý do bắt buộc khi chọn Rejected. |
| CÓ | Thu hồi/tạm ngưng công ty đã duyệt | Reject hoặc Deactivate; `JobVisibility.OpenToCandidates` ẩn job của công ty không Approved hoặc bị deactivate khỏi browse/detail/save/apply. Deactivate/Reactivate cũng báo cho employer Active ("Company suspended" kèm lý do / "Company reactivated"). Approve không gỡ tạm ngưng; công ty tạm ngưng hoặc owner bị khóa không đổi được đội ngũ và không checkout VNPay được. |
| CÓ | Đăng nhập admin | Role Admin được seed; tài khoản admin lấy từ cấu hình. |
| CÓ | Danh sách người dùng, tìm theo tên/email/vai trò | `/admin/accounts`: tab vai trò, tìm email/họ tên, lọc trạng thái, giữ filter trên URL (`GetUsersAsync(AdminUserQuery)`). |
| CÓ | Xem chi tiết người dùng (Profile, CV, applications) | `/admin/accounts/{id}`: tài khoản, roles, hồ sơ candidate (CV, Premium, 20 đơn gần nhất), membership employer, lịch sử thao tác admin. |
| CÓ | Khóa/Mở khóa tài khoản | `AdminService.SetUserActiveAsync(userId, active)`: chọn trạng thái đích, đọc lại DB trước khi quyết định (trùng trạng thái thì Conflict); khóa đổi security stamp nên access token và tab Blazor đang mở hết hiệu lực, thu hồi refresh token; chặn tự khóa, khóa Admin khác và mở lại tài khoản đã xóa dữ liệu; có audit log. |
| CÓ | Reset password | `AdminUserService.ResetPasswordAsync`: mật khẩu tạm ngẫu nhiên hiển thị một lần, thu hồi refresh token, đổi security stamp nên mọi phiên đang mở kết thúc ngay, audit không chứa mật khẩu; không áp dụng cho chính mình, admin khác và tài khoản đã xóa dữ liệu. |
| CÓ | Liệt kê tất cả tin tuyển dụng | `/admin/jobs`: paging, tìm tiêu đề/công ty, lọc trạng thái; tên tin Published link sang trang public, tên công ty link sang trang admin công ty, số đơn link sang danh sách hồ sơ của tin. |
| CÓ | Filter tin theo công ty/trạng thái | `/admin/jobs`: trạng thái, tìm kiếm, `?companyId=`, nổi bật, đã gỡ (`ListAsync(AdminJobQuery)`; API nhận cùng tham số). |
| CÓ | Hủy bỏ tin vi phạm | `JobAdminService.RemoveAsync` (2026-11-26): Closed + lý do/người gỡ/thời gian, giữ application/history, reject application đang mở và thông báo candidate + employer; employer không mở lại được. Hard delete chỉ cho tin chưa có application. |
| CÓ | Cấp/gia hạn/thu hồi tin nổi bật | `/admin/jobs`: Feature (số ngày + lý do, cộng dồn như mua) và Unfeature (kết thúc ngay). Có audit log. |
| CÓ | Thống kê ứng tuyển theo tin, công ty, tháng | `/admin/reports`: đơn theo tháng, top 10 công ty và top 10 tin theo số đơn. Employer mới đếm theo `Employer.JoinedAt`. |
| CÓ | Xem hồ sơ ứng tuyển khi có tranh chấp | `/admin/applications` (lọc ứng viên/email/job/công ty/trạng thái) và `/admin/applications/{id}`: CV đã đóng băng lúc nộp, thư xin việc, lịch sử trạng thái kèm người đổi, phỏng vấn, thông báo ứng viên đã nhận về job đó. Chỉ đọc. |
| CÓ | Xóa/Ẩn danh theo yêu cầu ứng viên | Trang chi tiết user → "Erase personal data" (`AdminPrivacyService`): chỉ tài khoản ứng viên (không phải thành viên Active của công ty), gõ lại email để xác nhận, bắt buộc lý do. Xóa hồ sơ, nội dung/file CV, thư xin việc, snapshot, việc đã lưu, hộp thư, yêu cầu join Pending/Rejected; đơn đang mở chuyển Withdrawn, lịch Scheduled bị hủy, tên bị gỡ khỏi thông báo "New application" của employer; khóa tài khoản dưới email `deleted-<id>@deleted.invalid` (không mở lại, không reset mật khẩu được); xóa email cũ khỏi audit log. Giữ đơn ứng tuyển (ngày/lịch sử/phỏng vấn), điểm review và thanh toán. |
| CÓ | Quản lý Category của Job | `/admin/categories` + `api/admin/categories`: thêm/sửa/xóa, tên duy nhất (không phân biệt hoa thường), chặn xóa khi còn job dùng; có audit log. |
| CÓ | Quản lý Skills | `/admin/skills` trên service CRUD sẵn có: tìm, lọc category, thêm/sửa, chặn xóa khi skill còn được dùng; có audit log. |
| CÓ | Quản lý gói dịch vụ (giá, số tin, thời hạn) | `/admin/plans`: sửa tên, giá, quota, thời hạn, thứ tự, mở/ngưng bán; Code/Audience cố định, FREE luôn miễn phí và mở bán, không xóa plan. Trang `/premium` đọc giá từ plan. |
| CÓ | Gán gói/sửa hạn mức cho công ty hoặc ứng viên | Cấp plan từ trang chi tiết công ty, cấp Premium từ trang chi tiết user; dùng chung quy tắc cộng hạn với VNPay (`EntitlementGrants`), ghi payment 0 VND `MANUAL-…` + audit log. |
| MỘT PHẦN | Danh sách thanh toán, đánh dấu đã trả/hoàn tiền | `/admin/payments` chỉ đọc, lọc trạng thái/mục đích/ngày/mã/email. Không đánh dấu đã trả hay hoàn tiền (ngoài scope; cần API refund VNPay). |
| CÓ | Báo cáo doanh thu theo tháng | `/admin/reports`: doanh thu theo tháng và theo `PaymentPurpose` (chỉ Paid, theo `PaidAt`). |
| CÓ | Dashboard | Thêm tổng đơn, đơn theo trạng thái, đơn 30 ngày, doanh thu và số payment Paid tháng này; link tới công ty Pending và Reports. |
| CÓ | Nhật ký thao tác admin | `AdminAuditLog` + `/admin/audit-logs`, ghi cùng transaction với thao tác admin. |
| CÓ | Gửi thông báo cho người dùng (tất cả/nhóm) | `/admin/broadcast`: tất cả, ứng viên, nhà tuyển dụng hoặc thành viên một công ty; xem trước số người nhận, chỉ tài khoản active, chèn theo lô 500, Kind `Broadcast`, audit kèm số người nhận. |
| CÓ | Duyệt/từ chối tin tuyển dụng | `/admin/jobs` lọc PendingApproval; `JobAdminService.ApproveAsync/RejectAsync`, lý do bắt buộc khi từ chối (≤ 500 ký tự), báo cho employer Active (Kind `JobReview`); employer chỉ Publish được tin đã duyệt, và sửa tiêu đề/mô tả/lương của tin đã duyệt thì tin quay về PendingApproval; gỡ tin hoặc đóng tin hủy lịch phỏng vấn Scheduled, gỡ tin kết thúc featured; có audit log. |
| CÓ | Quản lý thành viên nhà tuyển dụng | `/admin/employers` (`EmployerAdminService`): danh sách và hàng chờ, duyệt/từ chối membership, tạm ngưng/mở lại; duyệt không gỡ tạm ngưng, membership Rejected không mở lại được; có audit log. |
| CÓ | Kiểm duyệt đánh giá công ty | `/admin/reviews` (`ReviewAdminService`): danh sách, chi tiết, xem báo cáo vi phạm, ẩn review (xóa mềm kèm lý do) hoặc bác báo cáo; có audit log. |
| CÓ | Lịch sử huấn luyện và retrain ML | `/admin/model`: số bản ghi, accuracy, người train, thời gian, model path; nút retrain gọi `MatchScoreService.TrainAsync`, mỗi lần ghi một `ModelTrainingLog`. |
| CÓ | API quản trị | `api/admin/*` (`Controllers/Admin/`): companies, employers, jobs, reviews, billing, categories, broadcasts, applications, users/{id}/anonymize, cùng `api/admin/skills`. Chỉ JWT + role Admin; admin thực hiện được lấy từ token, không nhận từ body. |

### Giới hạn còn lại

- Hoàn tiền và đánh dấu đã trả thủ công chưa có (cần API refund VNPay); `/admin/payments` chỉ đọc.
- Xem hồ sơ ứng tuyển không ghi audit log; chỉ thao tác ghi mới được ghi.
- Thông báo employer gửi ứng viên giờ lưu job id. Thông báo tạo trước thay đổi này vẫn chỉ khớp theo tên job trong nội dung, nên hai job trùng tên có thể lẫn.
- Seeder chỉ nạp catalog category/skill khi bảng rỗng; DB đang chạy không tự nhận mục catalog mới thêm trong code.
- Xóa dữ liệu ứng viên không xóa file ảnh đại diện (chỉ xóa đường dẫn) và từ chối tài khoản đang là thành viên Active của công ty.
- Ẩn review không khôi phục được, và ứng viên không viết lại review cho công ty đó (unique index).
- Tìm kiếm ở companies, jobs, employers, skills, audit log chưa escape `%` và `_` trong LIKE.
- `api/admin/skills` trả `ApiResponse<T>`, các `api/admin/*` khác trả DTO trần.
- Featured thủ công vẫn cấp được cho tin chưa hiện với ứng viên hoặc của công ty bị tạm ngưng; cấp plan khác thay plan đang còn hạn mà không cảnh báo.
- Access token phát hành trước khi có claim security stamp (`hj_sst`) bị từ chối, nên sau lần deploy đầu mọi người phải đăng nhập lại.
- Các trang admin được kiểm bằng test tự động và render biểu đồ, chưa chạy E2E trên trình duyệt với dữ liệu thật.

### Bằng chứng chính

**Service** (`hotjob/Services/Admin/`)
- Tài khoản: `AdminService.cs` (danh sách, khóa/mở, dashboard, skill), `AdminUserService.cs` (chi tiết, reset mật khẩu), `AdminPrivacyService.cs` (xóa dữ liệu ứng viên)
- Công ty, thành viên, tin, review: `CompanyAdminService.cs`, `CompanyMemberNotifier.cs`, `EmployerAdminService.cs`, `JobAdminService.cs`, `ReviewAdminService.cs`, `AdminApplicationService.cs`
- Thương mại và báo cáo: `AdminBillingService.cs`, `AdminReportService.cs`, `hotjob/Services/Billing/EntitlementGrants.cs`
- Danh mục và vận hành: `CategoryAdminService.cs`, `AdminBroadcastService.cs`, `AdminAuditService.cs`, `AdminWriteTransaction.cs`
- Dùng chung: `hotjob/Services/Job/JobClosure.cs`, `hotjob/Models/Job/JobVisibility.cs`, `hotjob/Models/Admin/AdminAuditLog.cs`

**Trang Blazor** (`hotjob/Components/Pages/Admin/`)
- `AdminDashboard`, `AdminAccounts`, `AdminUserDetail`, `AdminCompanies`, `AdminCompanyDetail`, `AdminEmployers`, `AdminJobs`, `AdminApplications`, `AdminApplicationDetail`, `AdminReviews`, `AdminPayments`, `AdminPlans`, `AdminReports` (+ `AdminColumnChart`), `AdminSkills`, `AdminCategories`, `AdminBroadcast`, `AdminAuditLogs`, `AdminModel`

**API** (`hotjob/Controllers/Admin/` và `hotjob/Controllers/AdminSkillsController.cs`)
- `AdminControllerBase`, `CompanyAdminController`, `EmployerAdminController`, `JobAdminController`, `ReviewAdminController`, `BillingAdminController`, `CategoryAdminController`, `BroadcastAdminController`, `ApplicationAdminController`, `AdminStatusController`

**Test** (`hotjob/Tests/hotjob.Tests/AdminTests/`)
- `AdminModerationTests`, `AdminAuthorizationTests`, `AccountLockSafetyTests`, `AdminAuditHooksTests`, `AdminAuditServiceTests`, `AdminNotificationAndRemovalTests`, `AdminUserManagementTests`, `AdminCompanyOverviewTests`, `AdminJobFilterTests`, `AdminReportTests`, `AdminColumnChartTests`, `AdminBillingTests`, `AdminCatalogAndBroadcastTests`, `AdminApplicationAndPrivacyTests`, `AdminDecisionRegressionTests`, `AdminSkillServiceTests`, `AdminSkillsControllerTests`, `AdminTrainingLogTests`, `AdminListPagingTests`

---

## II. Chức năng Candidate

| Trạng thái | Chức năng | Ghi chú |
|---|---|---|
| CÓ | Đăng nhập/đăng xuất | JWT + refresh cookie. |
| CÓ | Đăng ký tài khoản | Register Candidate. |
| CÓ | Cập nhật thông tin cá nhân | `PATCH/PUT` profile qua `AccountService`. |
| CÓ | Tạo CV thủ công | Education, Skills, Experience. |
| KHÔNG | Upload CV và đọc/lọc Education, Skills, Experience | Chỉ lưu file PDF/DOC/DOCX; không có parser bóc tách nội dung. User phải tự thêm skill. |
| CÓ | Cập nhật CV | Sửa thuộc tính; upload file mới thay file cũ. |
| MỘT PHẦN | Gỡ CV | Xóa resume được nếu chưa từng dùng để apply. Resume đã apply bị chặn xóa. Không có thao tác chỉ gỡ file đính kèm. |
| CÓ | Tìm việc theo keyword, city, skill, job type | Có thêm filter category và salary. |
| CÓ | Xem công việc, chi tiết công việc | `JobDetail.razor`. |
| CÓ | Nộp CV | Apply với resume + cover letter; tạo snapshot file + summary. |
| CÓ | Rút CV | Chỉ khi application chưa Offered/Rejected/Withdrawn. |
| CÓ | Lưu công việc | Saved jobs. |
| CÓ | Tìm công ty theo keyword, industry, location | `Companies.razor`, `CompanyService.ListAsync`. |
| CÓ | Xem công ty, chi tiết công ty | `CompanyDetail.razor`. |
| CÓ | Đánh giá công ty 1-5 sao | Mỗi candidate một review/công ty. |
| CÓ | Trở thành nhà tuyển dụng | Tạo công ty mới hoặc join công ty có sẵn. |
| CÓ | Gia nhập công ty | Membership Pending chờ owner duyệt. |
| CÓ | Thành lập công ty | Company Pending chờ admin duyệt; owner Active ngay. |
| KHÔNG | Thông báo real time | Không có SignalR, Hub, polling. Badge chỉ refresh khi navigation/auth state đổi. |
| CÓ | Nhận thông báo kết quả ứng tuyển | Notification DB + trang Notifications. |
| CÓ | Nhận thông báo phỏng vấn | Gửi khi employer tạo lịch. |
| CÓ | Thanh toán gói Premium 1 tháng | VNPay; plan Premium Monthly 30 ngày. |
| CÓ | Xem điểm CV tương thích | Basic score miễn phí; advanced breakdown cần Premium. Không đúng cơ chế “chấm free lần đầu” vì basic score free mọi lần. |
| CÓ | Đẩy hồ sơ ứng viên | Candidate boosted được xếp trước trong employer candidate search. |
| MỘT PHẦN | User Profile gán nhãn Premium | Badge Premium chỉ có trên card candidate search. Không có badge trên profile riêng hoặc public profile. |

### Bằng chứng chính

- `hotjob/Services/Candidate/ResumeService.cs`
- `hotjob/Services/Candidate/ApplicationService.cs`
- `hotjob/Services/Candidate/CandidateService.cs`
- `hotjob/Services/Candidate/NotificationFeed.cs`
- `hotjob/Components/Pages/Profile.razor`
- `hotjob/Components/Pages/JobDetail.razor`
- `hotjob/Components/Pages/Jobs.razor`
- `hotjob/Components/Pages/Companies.razor`
- `hotjob/Components/Pages/CompanyDetail.razor`
- `hotjob/Components/Pages/Notifications.razor`
- `hotjob/Components/Pages/Premium.razor`

---

## III. Chức năng Employer

Cập nhật 2026-11-25: toàn bộ chức năng employer đã hoàn thiện. Ba mục từng ở mức MỘT PHẦN trong bản kiểm toán 2026-11-23 đã được bổ sung: freeze CV đầy đủ lúc apply, hiển thị actor trong lịch sử trạng thái, và gửi thông báo khi sửa/hủy lịch phỏng vấn.

| Trạng thái | Chức năng | Ghi chú |
|---|---|---|
| CÓ | Tạo công ty mới (Owner) | Company Pending; owner Active. |
| CÓ | Join company có sẵn | Membership Pending chờ owner duyệt. |
| CÓ | Công ty Pending chưa được đăng job | `JobService` yêu cầu company Approved. |
| CÓ | Member Pending chưa được dùng ATS | `EmployerGuard` yêu cầu membership Active và company Approved. |
| CÓ | Xem hồ sơ công ty | Thông tin, trạng thái xác minh, thành viên, độ hoàn thiện hồ sơ. |
| CÓ | Sửa hồ sơ công ty | Owner cập nhật website, ngành, địa điểm, quy mô, mô tả. |
| CÓ | Quản lý thành viên | Owner duyệt/từ chối member, xem danh sách. |
| CÓ | Đăng tin theo gói | Quota theo plan; chặn khi hết slot. |
| CÓ | Sửa tin | Cập nhật nội dung, category, skill. |
| CÓ | Xóa/Đóng tin | Draft xóa hẳn; Published đóng và mass-reject đơn đang mở. |
| CÓ | Danh sách tin | Filter trạng thái, search, paging, applicant count. |
| CÓ | Xem chi tiết tin | Đầy đủ thông tin, category, skill, trạng thái. |
| CÓ | Kiểm tra dữ liệu | Chặn lương sai, hạn nộp quá khứ, skill/category không tồn tại. |
| CÓ | Phân quyền | Chỉ Employer Active thuộc company Approved; chỉ thấy dữ liệu công ty mình. |
| CÓ | Hàng đợi ứng viên | Filter job/status, search tên/email; có thêm match filter/sort. |
| CÓ | Xem chi tiết đơn | Cover letter, lịch sử trạng thái và CV đóng băng tại thời điểm apply. `Application.SnapshotJson` lưu đầy đủ Education, Work Experience, Skills, summary và file URL. Đơn cũ không có snapshot thì dùng CV hiện tại và ghi nhãn "current CV". |
| CÓ | Chuyển trạng thái tuần tự | Pending → Viewed → Shortlisted → Interviewing → Offered; Reject từ trạng thái mở. |
| CÓ | Ghi lịch sử | Lưu actor, thời gian, ghi chú. UI hiện trạng thái, thời gian, ghi chú và email người thay đổi (hoặc "System"). |
| CÓ | Nhắn tin ứng viên | Notification trực tiếp. |
| CÓ | Đặt lịch phỏng vấn nhiều vòng | Cho phép tạo nhiều interview record; không có trường số vòng riêng. |
| CÓ | Tự nâng trạng thái | Shortlisted + tạo lịch → Interviewing. |
| CÓ | Sửa/Hủy lịch | Có cập nhật và cancel interview; nội dung thông báo được giới hạn 2000 ký tự. |
| CÓ | Thông báo lịch phỏng vấn | Gửi Notification cho candidate khi tạo, sửa (reschedule) và hủy lịch. |
| CÓ | Job hết hạn tự động | Background service chuyển Published quá hạn sang Expired. Applications vẫn giữ cho HR xử lý. |
| CÓ | Thông báo sự kiện | Đổi trạng thái, tạo/sửa/hủy lịch, nhắn tin đều tạo Notification cho candidate. |

### Bằng chứng chính

- `hotjob/Services/Employer/CompanyService.cs`
- `hotjob/Services/Employer/EmployerGuard.cs`
- `hotjob/Services/Employer/ApplicantService.cs`
- `hotjob/Services/Employer/InterviewService.cs`
- `hotjob/Services/Employer/NotificationService.cs`
- `hotjob/Services/Employer/ApplicantMapping.cs`
- `hotjob/Services/Candidate/ApplicationService.cs`
- `hotjob/Models/Application/ResumeSnapshot.cs`
- `hotjob/Services/Job/JobService.cs`
- `hotjob/Services/Job/JobExpiryService.cs`
- `hotjob/Components/Pages/Employer/Jobs.razor`
- `hotjob/Components/Pages/Employer/Interviews.razor`
- `hotjob/Components/Pages/Employer/Company.razor`

---

## IV. Khoảng trống ưu tiên

1. **Admin back-office**
   - User detail, reset password.
   - Company filter/detail/suspend.
   - Job filter và quản lý featured.
   - Plan/payment/revenue.
   - Audit log.
   - Broadcast notification.

2. **Upload CV parsing**
   - Bóc tách Education, Skills, Experience từ PDF/DOC/DOCX.
   - Cho candidate duyệt và sửa dữ liệu trước khi lưu.

3. **Realtime notifications**
   - SignalR hoặc polling.
   - Cập nhật badge và danh sách ngay khi employer đổi trạng thái/gửi tin.

4. **CV snapshot đầy đủ — ĐÃ XONG (2026-11-25)**
   - Freeze Education, Experience, Skills, summary và file URL trong `Application.SnapshotJson`.

5. **Thông báo khi sửa/hủy lịch phỏng vấn — ĐÃ XONG (2026-11-25)**
   - Gửi notification cho candidate khi reschedule hoặc cancel.

---

## V. Ghi chú kiểm chứng

- Đã chạy test tự động: 443 test pass lúc kiểm toán; 451 test pass sau khi hoàn thiện employer (2026-11-25).
- Chưa chạy E2E trình duyệt.
- Chưa kiểm tra hành vi thanh toán với VNPay sandbox trong lần audit này.
- 2026-11-26 (nhánh `phuong-admin`, admin giai đoạn 0): 599 test pass. Chỉ cập nhật các dòng mục I liên quan giai đoạn 0; các dòng khác chưa đối chiếu lại với nhánh này.
- 2026-11-26 (nhánh `phuong-admin`, admin giai đoạn 1): tìm/lọc tài khoản, trang chi tiết user, reset mật khẩu, trang chi tiết công ty, lọc tin, báo cáo + dashboard mở rộng; 627 test pass.
- 2026-11-27 (nhánh `phuong-admin`, admin giai đoạn 2): danh sách thanh toán, sửa gói, cấp plan/featured/Premium thủ công; 657 test pass.
- 2026-11-28 (nhánh `phuong-admin`, admin giai đoạn 3): trang Skills, CRUD Category, gửi thông báo hàng loạt; seeder chỉ nạp catalog vào bảng rỗng; 674 test pass.
- 2026-11-28 (nhánh `phuong-admin`): xem hồ sơ ứng tuyển khi tranh chấp, xóa/ẩn danh dữ liệu ứng viên; 682 test pass.
- 2026-11-28: đối chiếu lại toàn bộ mục I với code nhánh `phuong-admin`; bổ sung 5 chức năng đã có nhưng chưa ghi (duyệt tin, thành viên employer, kiểm duyệt review, ML, API), mục giới hạn và danh sách bằng chứng mới.
- 2026-11-29 (nhánh `phuong-admin`): sửa các lỗi từ đợt rà soát logic admin: phiên Blazor kiểm chữ ký JWT phía server, token gắn security stamp, khóa/mở theo trạng thái đích, sửa tin đã duyệt phải duyệt lại, quyết định của admin áp dụng cả ở luồng employer và billing, xóa dữ liệu đầy đủ hơn, gỡ/đóng tin hủy lịch phỏng vấn, báo cáo employer theo `JoinedAt`. Thêm `AdminDecisionRegressionTests` và `JobTests/JobReReviewTests`; 718 test pass.

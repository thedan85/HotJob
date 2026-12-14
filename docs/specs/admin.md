# Admin — làm gì và luồng dữ liệu

Chỉ seed lúc startup, không tự register. Không cần Candidate hay Employer profile.

## 1. Admin làm được gì

- Tồn tại nhờ seed roles + tài khoản admin cấu hình sẵn. Email đã có thì bỏ qua. Thiếu cấu hình thì warn và chỉ seed roles.
- Approve hoặc Reject Company. Reject bắt buộc có RejectionReason. Quyết định nào cũng đóng dấu verifier và thời gian, ghi audit log, rồi gửi Notification (Kind `CompanyReview`) cho các Employer membership Active, chưa bị deactivate, của Company. Member Pending không nhận.
- Duyệt lại Company theo cả hai chiều. Deactivate/Reactivate Company vi phạm; employer Active được báo ("Company suspended" kèm lý do nếu có, "Company reactivated"). Duyệt (Approve) và tạm ngưng (Deactivate) là hai quyết định riêng: Approve không gỡ tạm ngưng, chỉ Reactivate gỡ.
- Tìm user theo email/họ tên, lọc theo vai trò và trạng thái. Xem chi tiết user (hồ sơ candidate, CV, đơn ứng tuyển, membership employer, lịch sử thao tác admin). Lock và unlock account. Reset mật khẩu về mật khẩu tạm.
- Xem chi tiết công ty: hồ sơ, plan/quota, thành viên, job theo trạng thái, review, lịch sử duyệt.
- Lọc tin theo trạng thái, công ty, nổi bật, đã gỡ.
- Xem báo cáo theo tháng tại `/admin/reports` và số liệu tổng trên dashboard.
- Xem danh sách thanh toán (`/admin/payments`), sửa gói dịch vụ (`/admin/plans`), cấp plan/Premium/featured thủ công và thu hồi featured.
- Quản lý danh mục skill (`/admin/skills`) và category của job (`/admin/categories`).
- Gửi thông báo hàng loạt (`/admin/broadcast`).
- Xem hồ sơ ứng tuyển để xử lý tranh chấp (`/admin/applications`) và xóa dữ liệu cá nhân của ứng viên theo yêu cầu.
- Duyệt (Approve/Reject) tin tuyển dụng đang chờ. Gỡ tin vi phạm (Remove) kèm lý do. Xóa cứng chỉ cho tin chưa có application.
- Xem nhật ký thao tác admin tại `/admin/audit-logs`.
- Xem ModelTrainingLog. Bấm retrain thành công (đã fit được model) thì ghi một log row; lần thiếu dữ liệu/hold-out không train thì không ghi log.

## 2. Luồng dữ liệu chảy thế nào

**Duyệt Company:**
- Pending: Company mới tạo, chưa đăng job được.
- Approve: chuyển sang Approved, mở đăng job. Employer Active nhận notification "Company approved". Nếu công ty đang bị tạm ngưng thì vẫn giữ tạm ngưng, và thông báo nói rõ job còn bị ẩn cho tới khi được Reactivate.
- Reject: chuyển sang Rejected + RejectionReason. Từ lúc này chặn việc mới: không join thêm, không đăng/sửa job, owner không duyệt thêm thành viên (vẫn từ chối được yêu cầu join). Employer Active nhận notification "Company rejected" kèm lý do. Đồng thời đóng mọi application mở trên các job của Company: chuyển Rejected với history note `Company rejected by admin` (Deactivate thì note `Company deactivated by admin`), hủy lịch `Scheduled` và Candidate nhận notification "Application closed" — Approve/Reactivate lại sau đó không khôi phục các đơn đã đóng.
- Job của Company không Approved hoặc đã bị deactivate bị ẩn khỏi Candidate (`JobVisibility.OpenToCandidates`): không hiện ở browse/detail/recommend, không save, không apply được. Job và application vẫn giữ trong DB, nên khi công ty vừa Approved vừa active trở lại thì job hiện lại (nhưng application đã bị đóng lúc Reject/Deactivate giữ nguyên Rejected, không hồi phục).
- Công ty bị tạm ngưng, hoặc owner bị deactivate: owner không thay đổi được hồ sơ công ty hay đội ngũ, và không tạo được checkout VNPay (plan hay featured).

**Duyệt thành viên (admin):** Approve một membership Pending chỉ đổi trạng thái sang Active, không gỡ deactivate của admin. Membership đã Rejected không Reactivate được (giữ lý do từ chối); người đó phải gửi yêu cầu mới.

Ví dụ:
1. Thứ Hai Acme được Approved, HR đăng job "Junior .NET" và được duyệt.
2. Thứ Ba admin Rejected Acme vì "No business license". HR của Acme thấy lý do trong `/notifications`.
3. Kết quả: người mới không join Acme được, HR không đăng job mới được, job "Junior .NET" biến khỏi trang tìm việc và không apply được, các application đang mở của Acme bị đóng kèm note `Company rejected by admin`.
4. Thứ Năm Acme bổ sung giấy phép, admin Approve → "Junior .NET" hiện lại (nếu chưa hết hạn), nhưng các đơn đã đóng lúc bị Reject giữ nguyên Rejected.

**Inbox Employer:** Employer (kể cả tài khoản chỉ có role Employer) dùng chung trang `/notifications` và badge chưa đọc trên NavMenu với Candidate. Feed vẫn loại `JobAlert`.

**Phiên đăng nhập:** Access token mang dấu vân tay (SHA-256 rút gọn, claim `hj_sst`) của security stamp. Mỗi request API kiểm tài khoản còn active và stamp khớp; phiên Blazor kiểm lại mỗi phút. Khi phiên Blazor đăng nhập, server tự kiểm chữ ký JWT và lấy userId/roles từ token, không tin dữ liệu trình duyệt gửi lên. Lock, reset mật khẩu, xoá dữ liệu, và việc người dùng tự đổi mật khẩu hay email đều đổi stamp, nên mọi token và tab đang mở trước đó hết hiệu lực. Token phát hành trước khi có claim này không hợp lệ nữa, nên sau lần deploy đầu mọi người phải đăng nhập lại.

**Lock user:** Admin chọn trạng thái đích (Disable hoặc Enable), không phải lật trạng thái. Service đọc lại trạng thái trong DB trước khi quyết định; nếu tài khoản đã ở trạng thái đó (admin khác vừa làm, hoặc bấm đúp) thì trả Conflict và không ghi gì. Lock đặt IsActive = false, đổi security stamp và thu hồi các refresh token đang sống. Từ đó login, refresh, mọi access token cũ và mọi tab Blazor đang mở đều bị từ chối. User đã có Application thì lock thay vì xóa cứng vì Application restrict delete. Admin không tự lock mình và không lock được tài khoản Admin khác. Tài khoản đã xoá dữ liệu không Enable lại được.

Ví dụ: spammer bị lock lúc trưa. Login và refresh fail ngay; tab đang mở bị đăng xuất trong vòng một phút.

**Duyệt tin:** Approve hoặc Reject gửi notification (Kind `JobReview`) cho các employer Active của công ty; Reject kèm lý do. Approve không tự publish, employer tự bấm Publish. Khi employer sửa tiêu đề, mô tả, mức lương hoặc loại hình công việc (job type, sau blfix-job merge) của tin đã Approved/Published, tin quay về `PendingApproval` (bị ẩn) và cần được duyệt lại. Sửa kỹ năng, category, kinh nghiệm hay hạn nộp không cần duyệt lại. Reject một tin đang chờ mà còn application mở (tin quay về PendingApproval sau khi đã live) thì đóng các đơn mở đó: Rejected với history note `Job rejected by admin`, hủy lịch `Scheduled`, Candidate nhận notification "Application closed" (đơn Offered giữ nguyên).

**Gỡ tin (Remove):** Admin nhập lý do (bắt buộc, ≤ 500 ký tự). Job chuyển `Closed`, lưu `ModeratedAt`, `ModeratedByAdminId`, `ModerationReason`. Application đang mở (Pending/Viewed/Shortlisted/Interviewing) chuyển Rejected với history note `Job removed by admin`, lịch phỏng vấn `Scheduled` của các đơn đó chuyển `Cancelled`, và candidate nhận notification "Application closed" (nói rõ nếu có lịch phỏng vấn bị huỷ). Application Offered/Rejected/Withdrawn giữ nguyên. Featured đang chạy kết thúc ngay, không hoàn tiền. Employer Active nhận notification (Kind `JobModeration`) kèm lý do, thấy lý do trên trang My jobs, và không sửa hay mở lại job đó được. Gỡ lần hai trả Conflict. API: `POST /api/admin/jobs/{id}/remove`.

**Xóa cứng job:** chỉ cho job chưa có application nào. Có application thì trả Conflict và phải dùng Remove, vì xóa sẽ cascade mất application/history/interview.

**Employer đóng job:** application đang mở chuyển Rejected với history `Job closed`, lịch phỏng vấn `Scheduled` của các đơn đó bị huỷ, và candidate nhận notification "Application closed".

**ML:** Các rejection tự động (`IsAutoRejection`: `Job closed`, `Job removed by admin`, `Job rejected by admin`, `Job expired`, `Company rejected by admin`, `Company deactivated by admin`) không dùng làm mẫu âm khi train. Đơn của ứng viên đã xoá dữ liệu cũng không vào tập train, vì CV của họ không còn kỹ năng nào.

**Audit log:** Mỗi thao tác ghi của admin (company, employer, job approve/reject/remove/delete, review, lock/unlock, skill) ghi một dòng `AdminAuditLog` trong cùng transaction. Thao tác thất bại không ghi.

**Retrain:** Chạy tay (chỉ Admin thật) trên feature rút từ snapshot đóng băng lúc nộp đơn — `Application.SnapshotJson` (skill + số năm trên CV lúc nộp) và `Application.JobSnapshotJson` (skill yêu cầu, trọng số, MinYears, ExperienceRequired của job lúc nộp) — không bao giờ dùng ResumeSkill/JobSkill sống hiện tại, nên sửa CV hay sửa job sau khi đã có kết quả không làm đổi feature đã train. Loại khỏi tập train: application synthetic (`@example.invalid`, `IsSynthetic`), của user đã tắt tài khoản hoặc đã xóa (`@deleted.invalid`), và application bị auto-reject (`IsAutoRejection`: `Job closed`, `Job removed by admin`, `Job rejected by admin`, `Job expired`, `Company rejected by admin`, `Company deactivated by admin`). Mỗi lần train thành công (đã fit model, promote hay không) ghi một `ModelTrainingLog` (RecordCount, AccuracyScore, ModelFilePath, trainer, timestamp); lần không đủ dữ liệu/hold-out thì không train và không ghi log. Model chỉ được promote khi accuracy cao hơn model đang active trên hold-out theo nhóm candidate đủ lớn (hòa thì giữ nguyên model cũ). Không có lịch tự chạy. Bảng MatchScore đối với admin chỉ đọc.

**Reset mật khẩu:** Admin bấm Reset password trên trang chi tiết user (bấm hai lần để xác nhận). Hệ thống đặt mật khẩu tạm ngẫu nhiên 16 ký tự đạt policy, hiển thị một lần cho admin, thu hồi mọi refresh token (`RevokedReason = PasswordReset`) và đổi security stamp, nên mọi phiên đang mở của user đó kết thúc ngay. Audit log ghi hành động nhưng không ghi mật khẩu. Không áp dụng cho chính admin đang thao tác (dùng đổi mật khẩu trong profile), cho tài khoản Admin khác, và cho tài khoản đã xoá dữ liệu.

**Báo cáo:** Chọn 3/6/12/24 tháng gần nhất (tối đa 36 qua service), theo UTC, tháng hiện tại tính cả. Mỗi tháng gồm số đơn ứng tuyển (theo `AppliedAt`), Candidate mới (theo `CreatedAt` của tài khoản và role), Employer mới (theo `JoinedAt` của hồ sơ employer, vì phần lớn employer nâng cấp từ tài khoản candidate có sẵn), job mới, số payment Paid và doanh thu (chỉ `Status = Paid`, theo `PaidAt`, tách theo `PaymentPurpose`). Tháng không có dữ liệu hiện 0. Kèm top 10 công ty và top 10 tin theo số đơn trong khoảng.

**Gói dịch vụ:** Admin sửa tên, giá (số nguyên VND), số tin, thời hạn, thứ tự hiển thị và trạng thái mở bán. Code và đối tượng (Employer/Candidate) không đổi. Gói FREE luôn giá 0 và luôn mở bán vì mọi công ty quay về gói này khi hết hạn. Không xóa gói, chỉ ngưng bán. Giá mới áp dụng cho checkout mới; payment đang Pending giữ số tiền đã chốt lúc tạo. Trang Premium của ứng viên hiển thị giá và thời hạn từ gói `PREMIUM_MONTHLY`.

**Cấp thủ công:** Admin cấp một kỳ của plan cho công ty, một kỳ Premium cho ứng viên, hoặc featured N ngày (1–365) cho một job Published chưa hết hạn và chưa bị gỡ; lý do bắt buộc. Quy tắc cộng hạn giống hệt khi mua qua VNPay: còn hạn cùng gói thì cộng tiếp từ ngày hết hạn, khác gói hoặc đã hết hạn thì tính từ bây giờ. Mỗi lần cấp tạo một payment `Paid` 0 VND với mã `MANUAL-…` và ghi chú "Manual admin grant: <lý do>", nên hiện trong danh sách thanh toán nhưng không làm tăng doanh thu hay số payment đã trả trong báo cáo. Thu hồi featured kết thúc ngay (`FeaturedUntil = now`) và không hoàn tiền. Mọi thao tác ghi audit log vào công ty, user hoặc job tương ứng.

**Danh mục:** Skill và category chỉ xóa được khi không còn dùng (skill: không resume/job nào; category: không job nào). Tên category là duy nhất, không phân biệt hoa thường. Seed lúc khởi động chỉ nạp catalog mặc định khi bảng còn rỗng, nên thay đổi của admin được giữ nguyên.

**Thông báo hàng loạt:** Admin chọn đối tượng (tất cả ứng viên và nhà tuyển dụng, chỉ ứng viên, chỉ nhà tuyển dụng, hoặc thành viên Active của một công ty), nhập tiêu đề ≤ 200 và nội dung ≤ 2000 ký tự, xem trước số người nhận rồi xác nhận gửi. Chỉ tài khoản đang active nhận; admin không nhận vì không có inbox. Thông báo có Kind `Broadcast`, hiện trong `/notifications`, không thu hồi được. Audit log ghi đối tượng và số người nhận.

**Tranh chấp hồ sơ:** Admin tìm đơn theo ứng viên, email, job, công ty hoặc trạng thái, rồi xem: CV đúng như lúc nộp (snapshot), thư xin việc, toàn bộ lịch sử trạng thái kèm email người đổi và ghi chú, lịch phỏng vấn, và các thông báo ứng viên đã nhận về job đó (từ ngày nộp). Mọi thông báo employer gửi ứng viên (tin nhắn tự do, đổi trạng thái, lịch phỏng vấn) đều mang job id (sau blfix-pipeline merge) nên được khớp chính xác; chỉ các thông báo cũ chưa có job id (null) mới khớp theo tên job trong nội dung. Thông báo candidate withdraw gửi tới Employer cũng mang job id (sau blfix-pipeline merge) để khớp ở feed Employer. Trang chỉ đọc; mỗi lần xem chi tiết hồ sơ ứng tuyển ghi một mục audit `ApplicationView`.

**Xóa dữ liệu cá nhân:** Chỉ áp dụng cho tài khoản ứng viên (không admin, không phải chính mình, không đang là thành viên Active của công ty). Admin nhập lý do và gõ lại email để xác nhận. Hệ thống xóa các trường hồ sơ, nội dung và file CV (resume chưa dùng để nộp thì xóa hẳn, resume đã nộp thì làm rỗng vì đơn còn trỏ tới), thư xin việc và snapshot trong đơn, việc đã lưu, hộp thư, liên kết đăng nhập ngoài; yêu cầu join công ty còn Pending hoặc đã Rejected bị xoá cùng role Employer, và tên trong audit log của yêu cầu đó được thay bằng `[deleted user]`. Đơn đang mở chuyển `Withdrawn` (history note `Candidate data erased`), lịch phỏng vấn `Scheduled` chuyển `Cancelled`; đơn Offered hoặc đã đóng giữ kết quả. Thông báo "New application" của employer giữ lại nhưng bỏ tên ứng viên và tên CV. Tài khoản bị khóa dưới email `deleted-<id>@deleted.invalid`, thu hồi phiên, và email cũ trong audit log được thay bằng `[deleted user]`; sau đó không Enable lại và không reset mật khẩu được. Giữ lại đơn ứng tuyển (ngày, lịch sử, phỏng vấn) để pipeline của nhà tuyển dụng không gãy, điểm và nội dung review để điểm công ty không đổi, và thanh toán cho kế toán. Không hoàn tác được. File CV bị xóa sau khi DB commit.

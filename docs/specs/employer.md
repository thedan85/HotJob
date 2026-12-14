# Employer — làm gì và luồng dữ liệu

Một user có một Employer row gắn với một Company. Cùng user đó có thể giữ thêm Candidate profile.

## 1. Employer làm được gì

- Register bằng cách tạo Company mới (thành owner, Active ngay, Company chờ duyệt) hoặc join Company có sẵn (Pending chờ owner duyệt).
- Chờ trong lúc Company Pending. Chỉ Company Approved mới được đăng job.
- Đăng và sửa JobPosting kèm Category, Skill + ImportanceWeight, lương, ExpiryDate. Vòng đời job: Draft → PendingApproval → Approved → Published → Closed/Expired, hoặc Rejected khi Admin từ chối; sửa nội dung đã duyệt (tiêu đề/mô tả/lương/job type, sau blfix-job merge) thì quay về PendingApproval chờ duyệt lại. Job Draft chưa có application thì xóa hẳn; Draft đã có application thì đóng (close) thay vì xóa cứng. Job Published thì close.
- Xem job của Company mình kèm số lượng Application. Tìm kiếm, lọc.
- Duyệt đơn: lọc theo job và status, tìm theo tên hoặc email, xem Snapshot CV đặt cạnh Resume live.
- Chuyển Application tiến từng bước Pending → Viewed → Shortlisted → Interviewing → Offered, hoặc Reject từ bất kỳ trạng thái mở nào, kể cả Offered (retract offer). Đặt trùng status thì coi như no-op. Không được đặt Withdrawn.
- Nhắn thủ công cho Candidate.
- Tạo nhiều Interview cho mỗi Application. Dời lịch, sửa, hủy. Application đã Offered/Rejected/Withdrawn thì không đặt thêm.
- Owner duyệt hoặc từ chối member xin join, sửa thông tin Company.

## 2. Luồng dữ liệu chảy thế nào

**Join hoặc tạo Company:** Employer đưa `Ejmployer.CompanyProfileId` có sẵn (Join) hoặc `CompanyProfile.CompanyName` mới (Tạo), không bao giờ cả hai. `CompanyProfile.CompanyName` mới phải unique. Tạo mới cho ra `Employer{IsOwner=true, MembershipStatus=Active}` và `CompanyProfile{Status=Pending}`. Join cho ra `Employer{IsOwner=false, MembershipStatus=Pending}`. Mọi API Employer đòi `Employer.MembershipStatus=Active`, riêng API job đòi thêm `CompanyProfile.Status=Approved`. Join `CompanyProfile{Status=Rejected}` thì bị từ chối.

Ví dụ: HR lập "Acme Corp" xong Active nhưng chưa đăng được job cho tới khi admin duyệt. Một HR khác join Acme thì phải chờ owner duyệt mới thấy hộp ATS.

**Đăng job:** Job thuộc về Company, đóng dấu CreatedByEmployerId. Tác giả rời đi thì author null, job ở lại. Bộ skill và category thay nguyên cụm trong một lần. Lương min/max ngược nhau, ExpiryDate quá khứ, Skill hoặc Category không tồn tại đều bị từ chối; chỉ gửi được status Draft hoặc Published, trong đó gửi Published thì tin vào PendingApproval chờ Admin duyệt chứ không tự lên Published.

**Close job:** Job Draft chưa có application thì xóa hẳn row; Draft đã có application thì đóng thay vì xóa cứng để giữ application/history/interview. Close job Published thì chuyển sang Closed và mass-reject mọi Application đang mở (Pending/Viewed/Shortlisted/Interviewing), mỗi đơn thêm một history row ghi "Job closed", hủy lịch `Scheduled` của các đơn đó và báo Candidate. Offered, Rejected, Withdrawn giữ nguyên. Job hết hạn (Expired) cũng mass-reject đơn mở, hủy lịch Scheduled và báo Candidate như Close (với note "Job expired"), chỉ khác là hết hạn tự động chứ không đóng tay.

Ví dụ: Acme close job "Intern .NET". Mười đơn Pending thành Rejected kèm ghi chú "Job closed". Hai đơn đã Offered giữ nguyên.

**Duyệt ATS:** Mọi query lọc theo CompanyProfileId của mình(HR công ty khác không thấy Application của công ty mình), id lạ trả về not found. Mỗi bước tiến ghi history row và gửi Notification cho Candidate. Nhảy cóc bị từ chối(Bắt buộc đi từ Pending->Viewed->Shortlisted->Interviewing->Offered). Reject từ Offered là retract offer. Withdraw là quyền của Candidate.

Ví dụ: HR chuyển Application Lan từ Pending sang Viewed kèm note "CV looks good". Lan nhận Notification. HR thử chuyển  Application từ Viewed thẳng sang Offered thì bị từ chối.

**Interview:** Đặt lịch tạo Interview row kèm Notification cho Candidate ghi ngày giờ và địa điểm. Đặt lịch cho đơn Pending/Viewed/Shortlisted thì tự nâng lên Interviewing (ngoại lệ của ATS). Đơn đã Offered/Rejected/Withdrawn thì từ chối đặt lịch mới.

Ví dụ: Lan đang Shortlisted. HR đặt vòng 1. Status của  application Lan thành Interviewing kèm history "Interview scheduled."

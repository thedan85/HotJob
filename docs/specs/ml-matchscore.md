# ML MatchScore — tính thế nào

Điểm hợp giữa một Resume và một JobPosting, thang 0–100, hiện trước nút Apply. Điểm chính luôn là mức độ phủ skill có trọng số (skill-coverage:v1), không phụ thuộc model đã train hay chưa.

Khi train, input lấy từ snapshot đóng băng lúc nộp đơn: Application.SnapshotJson (skill + số năm trên CV lúc nộp) và Application.JobSnapshotJson (skill yêu cầu, trọng số, MinYears và ExperienceRequired của job lúc nộp). Skill sống hiện tại không bao giờ được dùng lại cho các row lịch sử, nên sửa CV hay sửa job sau khi đã có kết quả không làm đổi feature đã train.

## 1. Feature rút từ dữ liệu

Với một cặp Resume + JobPosting:

- Skill chung: giao của ResumeSkill.SkillId và JobSkill.SkillId.
- MatchedWeightRatio = tổng ImportanceWeight của skill chung (tính theo credit từng phần khi dưới MinYears) / tổng ImportanceWeight job yêu cầu.
- MatchedCountRatio = số skill chung / số skill job yêu cầu.
- ExperienceGap = YearsOfExperience lớn nhất trong các skill chung − JobPosting.ExperienceRequired (số năm không cộng dồn giữa các skill). Skill không nằm trong yêu cầu của job không được tính vào.
- HasAllRequired = 1 nếu Resume có đủ mọi skill job yêu cầu và mỗi skill đạt MinYears của job (MinYears = 0 nghĩa là chỉ cần có mặt), ngược lại 0.

Ví dụ: job cần C# (weight 9) + SQL (weight 6). Resume chỉ có C#.
MatchedWeightRatio = 9/15 = 0.6. MatchedCountRatio = 1/2 = 0.5. HasAllRequired = 0.

## 2. Điểm chính: weighted skill coverage (luôn dùng)

MatchPercentage luôn là MatchedWeightRatio × 100, ghi AlgorithmUsed là skill-coverage:v1, bất kể đã có model train hay chưa. Đây là con số mà badge, bộ lọc, sắp xếp và job alert đều dùng, và nó hiển thị dạng số nguyên làm tròn xuống (floor).

Ví dụ trên cho 60%. Resume có thêm SQL 2 năm thì lên 100%.

## 3. Model ML.NET FastTree (train để tham chiếu, không phải điểm chính)

Khi đã có nhiều Application tới trạng thái cuối, mỗi cặp từng nộp đơn thành một row train:

- Label Hired = 1 nếu Application.CurrentStatus là Offered, = 0 nếu Rejected hay Withdrawn.
- Chỉ lấy row thật: application synthetic (@example.invalid, IsSynthetic), user đã tắt tài khoản và user đã xóa (@deleted.invalid) đều bị loại khỏi mọi lần train/promotion. Application bị auto-reject (`IsAutoRejection`: `Job closed`, `Job removed by admin`, `Job rejected by admin`, `Job expired`, `Company rejected by admin`, `Company deactivated by admin`) cũng bị loại.
- Feature lấy từ snapshot lúc nộp (xem đầu file), không lấy từ skill sống hiện tại.
- Chia train/test theo nhóm candidate: mọi application của cùng một candidate nằm cùng một phía, nên hold-out không chứa người model đã học.
- Pipeline: Concatenate 4 feature thành Features, trainer FastTree binary classification.
- Đánh giá lấy AccuracyScore trên hold-out. Model chỉ được promote khi accuracy cao hơn model đang active (hòa thì giữ nguyên model cũ) và hold-out đủ lớn. Retrain được serialize bằng một lock tĩnh và ghi log trong một transaction, nên luôn có đúng một log active khớp với file đang serve.
- Mỗi lần train thành công (đã fit được model, promote hay không) ghi một ModelTrainingLog gồm RecordCount, AccuracyScore, ModelFilePath, người train (phải là Admin thật), thời điểm train và cờ IsSynthetic = false cho run thật; lần thiếu dữ liệu/hold-out không train thì không ghi ModelTrainingLog. Mọi run đã train đều ghi thêm một mục audit của Admin.

## 4. Chấm điểm

Với cặp Resume + Job mới chưa nộp:

- Rút 4 feature như mục 1 từ dữ liệu hiện tại.
- MatchPercentage = MatchedWeightRatio × 100 (mục 2). Upsert vào MatchScores theo cặp JobPostingId + ResumeId, kèm AlgorithmUsed là skill-coverage:v1 và CalculatedAt. Nếu row cache có percentage lệch với dữ liệu hiện tại thì tính lại ngay, để percentage luôn khớp breakdown.
- Đường candidate-facing chỉ chấm job đang Published và chưa hết hạn; job ở Draft/PendingApproval/Approved/Rejected/Closed/Expired hoặc đã hết hạn không được chấm cho candidate và không sinh row mới. Đường employer `EnsureCoverageAsync` không gated theo Published, có thể lưu coverage cho job lịch sử/ứng viên đã nộp đơn.
- Probability của FastTree chỉ là tín hiệu thô phụ, hiện riêng trong phân tích Premium (chưa hiệu chỉnh). Probability không bao giờ được ghi vào MatchPercentage.
- Tính lại khi xem job có chọn Resume, hoặc khi skill đổi ở bên Resume hay bên Job.

Ví dụ: job cần C# (9) + SQL (6), Resume chỉ có C# → badge hiện 60% skill coverage. Màn Premium hiện thêm tín hiệu model thô (ví dụ 42) cạnh con số 60% đó, không thay thế nó.

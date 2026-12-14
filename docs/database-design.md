# HotJob — Database Design (ASP.NET Identity + ATS Job Board)

7 bảng Identity (`AspNetUsers`...`AspNetRoleClaims` do `IdentityDbContext<ApplicationUser>` sinh) + 21 bảng domain = **28 bảng**.

## Entities (21 domain)

| # | Entity | File | FK chính |
|---|--------|------|----------|
| 1 | `Candidate` | Models/Users/Candidate.cs | UserId → AspNetUsers (1-1) |
| 2 | `Employer` | Models/Users/Employer.cs | UserId → AspNetUsers (1-1), CompanyProfileId → CompanyProfiles (n-1), IsOwner, MembershipStatus Pending/Active/Rejected |
| 3 | `CompanyProfile` | Models/Users/CompanyProfile.cs | Status Pending/Approved/Rejected, VerifiedAt, VerifiedByAdminId, RejectionReason |
| 4 | `Resume` | Models/Resume/Resume.cs | CandidateId → Candidates |
| 5 | `Education` | Models/Resume/Education.cs | ResumeId → Resumes (cascade) |
| 6 | `WorkExperience` | Models/Resume/WorkExperience.cs | ResumeId → Resumes (cascade) |
| 7 | `Skill` | Models/Skill.cs | dùng chung |
| 8 | `ResumeSkill` | Models/Resume/ResumeSkill.cs | PK(ResumeId, SkillId), YearsOfExperience |
| 9 | `JobPosting` | Models/Job/JobPosting.cs | CompanyProfileId, CreatedByEmployerId (SetNull), Status Draft/PendingApproval/Approved/Published/Rejected/Closed/Expired, ExpiryDate |
| 10 | `JobCategory` | Models/Job/JobCategory.cs | master |
| 11 | `JobCategoryMapping` | Models/Job/JobCategoryMapping.cs | PK(JobPostingId, JobCategoryId), n-n |
| 12 | `JobSkill` | Models/Job/JobSkill.cs | PK(JobPostingId, SkillId), ImportanceWeight |
| 13 | `Application` | Models/Application/Application.cs | JobPostingId, ResumeId (Restrict), CandidateId, CurrentStatus, SnapshotFileUrl + SnapshotSummary (freeze), unique(JobPostingId, CandidateId) |
| 14 | `ApplicationStatusHistory` | Models/Application/ApplicationStatusHistory.cs | ApplicationId (cascade), ChangedByUserId → AspNetUsers (SetNull) — audit ATS |
| 15 | `Interview` | Models/Application/Interview.cs | ApplicationId (cascade) |
| 16 | `Review` | Models/Review.cs | CompanyProfileId, CandidateId, unique(Company, Candidate) |
| 17 | `SavedJob` | Models/SavedJob.cs | PK(CandidateId, JobPostingId) |
| 18 | `Notification` | Models/Notification.cs | UserId → AspNetUsers |
| 19 | `MatchScore` | Models/ML/MatchScore.cs | PK(JobPostingId, ResumeId) |
| 20 | `ModelTrainingLog` | Models/ML/ModelTrainingLog.cs | TrainedByUserId → AspNetUsers (SetNull) |
| 21 | `RefreshToken` | Models/Users/RefreshToken.cs | UserId → AspNetUsers (cascade), TokenHash unique |

ATS = Applicant Tracking System: hệ theo dõi tuyển dụng Job → Apply → Viewed → Shortlisted → Interview → Offer/Reject.

## Flows

1. **Auth (Identity):** Register → role Candidate (tạo `Candidates`). Become Employer → tạo `Employers` + gán role Employer (1 user giữ cả 2 profile). Admin seed sẵn. `Candidates.UserId` / `Employers.UserId` FK string → AspNetUsers.Id.
2. **Company verify:** Employer (từ Become Employer) tạo CompanyProfiles(Status=Pending) → Admin Approve/Rejected(+RejectionReason) → chỉ Approved mới Post Job. Member xin join Employers(MembershipStatus=Pending) → Owner duyệt Active.
3. **Apply:** check Job Published + ExpiryDate > Now → copy file CV → Applications.SnapshotFileUrl + SnapshotSummary (freeze, HR xem bản lúc nộp) → unique(Job, Candidate) chống trùng đơn đang active (Withdrawn/Rejected thì nộp lại được, revive row cũ).
4. **ATS state machine:** Pending → Viewed → Shortlisted → Interviewing → Offered; Reject từ mọi trạng thái mở kể cả Offered (retract offer); Candidate withdraw kể cả Offered (decline offer), chỉ Rejected/Withdrawn là terminal; đặt lịch interview tự nâng Pending/Viewed/Shortlisted lên Interviewing; Employer chỉ Job thuộc Company mình; Admin all. Mỗi chuyển insert ApplicationStatusHistory.
5. **Close/Expire:** Close chủ động → apps đang Pending/Viewed/Shortlisted/Interviewing mass chuyển Rejected, Notes="Job closed", hủy lịch Scheduled và báo Candidate. ExpiryDate qua → Status Expired, ẩn khỏi list Candidate, đồng thời mass-reject các app mở như Close (Notes="Job expired", hủy lịch Scheduled, báo Candidate). Hết hạn không cho apply mới.
6. **Ownership:** mọi query lọc theo CandidateId / CompanyProfileId. ML MatchScore tính từ ResumeSkills ↔ JobSkills.

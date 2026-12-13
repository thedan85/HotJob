namespace hotjob.Models.Application;

/// <summary>Job requirements frozen as JSON when an application was submitted.</summary>
public sealed record JobSnapshot(
    int ExperienceRequired,
    IReadOnlyList<JobSnapshotSkill> Skills);

/// <summary>One required skill frozen into a job snapshot.</summary>
public sealed record JobSnapshotSkill(int SkillId, double ImportanceWeight, int MinYears);

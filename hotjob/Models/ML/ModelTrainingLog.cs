using System.ComponentModel.DataAnnotations;

namespace hotjob.Models.ML;

/// <summary>Log entry of one ML model training run.</summary>
public class ModelTrainingLog
{
    public int Id { get; set; }

    [Range(1, int.MaxValue)]
    public int RecordCount { get; set; }

    [Range(0, 1)]
    public double AccuracyScore { get; set; }

    [MaxLength(500)]
    public string? ModelFilePath { get; set; }

    [MaxLength(255)]
    public string? TrainedByUserId { get; set; }

    public DateTime TrainedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Whether this run's model is the one currently used for scoring.</summary>
    public bool IsActive { get; set; }

    /// <summary>True when the run trained on synthetic demo data. Synthetic rows are excluded from training, so real runs are false.</summary>
    public bool IsSynthetic { get; set; }

    /// <summary>True only for logs written by current training code. Legacy logs (written before snapshot training) are untrusted: startup reconciliation retires them and their model file.</summary>
    public bool IsTrusted { get; set; }

    /// <summary>SHA-256 hex of the promoted model file. Reconciliation matches the serving file by content hash, so a copied file with fresh timestamps still matches its log.</summary>
    [MaxLength(64)]
    public string? ModelFileHash { get; set; }

    /// <summary>User who triggered the training run. Null for scheduled runs.</summary>
    public Users.ApplicationUser? TrainedBy { get; set; }
}

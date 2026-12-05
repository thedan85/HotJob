using System.ComponentModel.DataAnnotations;

namespace hotjob.DTOs.Admin;

public sealed record AdminCategoryDto(int Id, string Name, string? Description, int JobCount);

public sealed class SaveCategoryRequest
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Description { get; set; }
}

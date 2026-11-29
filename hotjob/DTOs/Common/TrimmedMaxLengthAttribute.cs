using System.ComponentModel.DataAnnotations;

namespace hotjob.DTOs.Common;

/// <summary>MaxLength measured on the trimmed value without changing the supplied object.</summary>
public sealed class TrimmedMaxLengthAttribute(int length) : MaxLengthAttribute(length)
{
    public override bool IsValid(object? value) =>
        base.IsValid(value is string text ? text.Trim() : value);
}

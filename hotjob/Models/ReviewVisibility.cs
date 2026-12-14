using System.Linq.Expressions;

namespace hotjob.Models;

/// <summary>
/// Single definition of a publicly countable review: not hidden by a moderator and
/// written by a candidate whose account is still active. Reviews by locked/inactive
/// accounts stay stored for the audit trail but leave every public aggregate and list.
/// </summary>
public static class ReviewVisibility
{
    public static Expression<Func<Review, bool>> IsPublic { get; } =
        review => !review.IsDeleted && review.Candidate.User.IsActive;
}

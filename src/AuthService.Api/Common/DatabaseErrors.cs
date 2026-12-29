using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuthService.Api.Common;

internal static class DatabaseErrors
{
    /// <summary>Whether the save failed because a row it points to is not there.</summary>
    public static bool IsForeignKeyViolation(this DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation };
}

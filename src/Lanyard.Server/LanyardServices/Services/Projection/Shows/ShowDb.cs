using Lanyard.Infrastructure.DataAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lanyard.Application.Services.Projection.Shows;

internal static class ShowDb
{
    /// <summary>
    /// A transaction on Postgres; none on EF InMemory (tests), which throws on one. Checked by
    /// provider name rather than IsRelational(): the integration tests' host still has Npgsql's
    /// services registered next to InMemory's, which makes IsRelational() say yes.
    /// </summary>
    public static async Task<IDbContextTransaction?> BeginTransactionIfSupportedAsync(ApplicationDbContext ctx, CancellationToken cancellationToken = default) =>
        ctx.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true
            ? null
            : await ctx.Database.BeginTransactionAsync(cancellationToken);
}

using Fulow.Infrastructure.Persistence.Context;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fulow.Api.Migrations;

/// <summary>Indexes for the searches of the job list and the execution list.</summary>
[DbContext(typeof(FulowDbContext))]
[Migration("20261226010000_ListSearchIndexes")]
public partial class _20261226010000_ListSearchIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The job search looks for text anywhere in five columns, which only a trigram index can answer. pg_trgm ships with
        // PostgreSQL, but a managed server may not allow it: the search then works as before, only without the index. The
        // index is not part of the EF model, because it is not on every installation.
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                CREATE EXTENSION IF NOT EXISTS pg_trgm;
                CREATE INDEX IF NOT EXISTS "IX_ScheduledJobs_Search" ON "ScheduledJobs" USING gin
                    ("DisplayName" gin_trgm_ops, "Description" gin_trgm_ops, "Tags" gin_trgm_ops, "JobNameInWorker" gin_trgm_ops, "ExternalJobId" gin_trgm_ops);
            EXCEPTION WHEN OTHERS THEN
                RAISE WARNING 'The search index of the job list was not created: %', SQLERRM;
            END $$;
            """);

        // Without a lock on the table, which can be very large.
        migrationBuilder.CreateIndex(name: "IX_JobOccurrences_JobName", table: "JobOccurrences", column: "JobName")
                        .Annotation("Npgsql:CreatedConcurrently", true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_JobOccurrences_JobName", table: "JobOccurrences")
                        .Annotation("Npgsql:CreatedConcurrently", true);

        // The extension stays: something else in the database may use it.
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_ScheduledJobs_Search";""");
    }
}

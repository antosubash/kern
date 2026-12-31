using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kern.Playground.Data.Migrations;

/// <inheritdoc />
public partial class AddTaskXminConcurrency : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // PostgreSQL's built-in xmin system column requires no DDL changes.
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // PostgreSQL's built-in xmin system column requires no DDL changes.
    }
}

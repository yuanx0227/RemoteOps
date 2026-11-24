using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace RemoteOps.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class MemoryProgressiveDisclosure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "HitCount",
                table: "memories",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastUsedAt",
                table: "memories",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "memories",
                type: "character varying(60)",
                maxLength: 60,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "memory_revisions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    MemoryId = table.Column<long>(type: "bigint", nullable: false),
                    Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SiteId = table.Column<int>(type: "integer", nullable: true),
                    Title = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    CaseId = table.Column<long>(type: "bigint", nullable: true),
                    UserId = table.Column<int>(type: "integer", nullable: true),
                    Time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_memory_revisions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_memory_revisions_MemoryId_Id",
                table: "memory_revisions",
                columns: new[] { "MemoryId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_memory_revisions_Time",
                table: "memory_revisions",
                column: "Time");

            // 升级前已有的记忆补一条新增记录，这样删除后也能从变更记录里恢复。
            migrationBuilder.Sql("""
                INSERT INTO memory_revisions ("MemoryId", "Action", "SiteId", "Title", "Content", "Source", "Reason", "CaseId", "UserId", "Time")
                SELECT "Id", 'create', "SiteId", "Title", "Content", "Source", '升级前已有的记忆', "CaseId", "CreatedById", "CreatedAt"
                FROM memories;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "memory_revisions");

            migrationBuilder.DropColumn(
                name: "HitCount",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "LastUsedAt",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "memories");
        }
    }
}

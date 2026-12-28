using Microsoft.EntityFrameworkCore.Migrations;

namespace QMSApplication.Migrations;

public partial class DepartmentBench : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>("TeamLeadId", "PortalUsers", type: "bigint", nullable: true);
        migrationBuilder.AddColumn<long>("OwningDepartmentId", "MDRecords", type: "bigint", nullable: true);
        migrationBuilder.AlterColumn<string>("DepartmentName", "MDRecords", type: "varchar(120)",
            maxLength: 120, nullable: true, oldClrType: typeof(string), oldType: "varchar(50)", oldMaxLength: 50, oldNullable: true);
        migrationBuilder.CreateIndex("IX_PortalUsers_TeamLeadId", "PortalUsers", "TeamLeadId");
        migrationBuilder.CreateIndex("IX_MDRecords_OwningDepartmentId", "MDRecords", "OwningDepartmentId");
        migrationBuilder.AddForeignKey("FK_PortalUsers_PortalUsers_TeamLeadId", "PortalUsers",
            "TeamLeadId", "PortalUsers", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
        migrationBuilder.Sql("""
            UPDATE PortalUsers u
            JOIN TeamMemberships m ON m.UserId = u.Id
            JOIN Teams t ON t.Id = m.TeamId AND t.DepartmentId = u.DepartmentId
            JOIN PortalUsers l ON l.Id = t.LeadUserId AND l.DepartmentId = u.DepartmentId
            SET u.TeamLeadId = l.Id
            WHERE u.IsActive = 1 AND u.IsApproved = 1 AND l.IsActive = 1 AND l.IsApproved = 1
              AND LOWER(TRIM(u.Role)) IN ('user','member')
              AND LOWER(TRIM(l.Role)) IN ('team lead','teamlead','tl','team lead (tl)');
            """);
        migrationBuilder.Sql("""
            UPDATE MDRecords r JOIN Teams t ON t.Id = r.TeamId
            SET r.OwningDepartmentId = t.DepartmentId WHERE t.DepartmentId IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new System.NotSupportedException("Restore the pre-migration database and matching application together to preserve assignment history.");
}

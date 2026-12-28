using Microsoft.EntityFrameworkCore.Migrations;

namespace QMSApplication.Migrations;

public partial class RemoveLegacyTeams : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE PROCEDURE pmt_remove_legacy_teams_20261228()
            SQL SECURITY INVOKER
            BEGIN
              DECLARE EXIT HANDLER FOR SQLEXCEPTION
              BEGIN
                ROLLBACK;
                RESIGNAL;
              END;
              IF NOT EXISTS (SELECT 1 FROM __EFMigrationsHistory WHERE MigrationId='20261224120000_DepartmentBench')
                 OR EXISTS (SELECT 1 FROM __EFMigrationsHistory WHERE MigrationId>'20261224120000_DepartmentBench')
                 OR EXISTS (SELECT 1 FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE()
                      AND LOWER(TABLE_NAME)='applicationauditevents') THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Unexpected migration state. Run review and inspect database.';
              END IF;
              IF EXISTS (SELECT 1 FROM MDRecords WHERE TeamId IS NOT NULL AND OwningDepartmentId IS NULL)
                 OR EXISTS (SELECT 1 FROM MDRecords r LEFT JOIN Departments d ON d.Id=r.OwningDepartmentId
                             WHERE r.OwningDepartmentId IS NOT NULL AND d.Id IS NULL) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Resolve linked deliverable department ownership before cleanup.';
              END IF;
              IF EXISTS (SELECT 1 FROM PortalUsers u LEFT JOIN PortalUsers l ON l.Id=u.TeamLeadId
                   WHERE u.TeamLeadId IS NOT NULL AND
                   (l.Id IS NULL OR u.DepartmentId IS NULL OR l.DepartmentId IS NULL OR u.DepartmentId<>l.DepartmentId
                   OR l.IsActive=0 OR l.IsApproved=0 OR LOWER(TRIM(l.Role)) NOT IN ('team lead','teamlead','tl','team lead (tl)')
                   OR u.IsActive=0 OR u.IsApproved=0 OR LOWER(TRIM(u.Role)) NOT IN ('user','member'))) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Invalid lead assignment. Resolve review results before cleanup.';
              END IF;
              IF EXISTS (SELECT 1 FROM information_schema.KEY_COLUMN_USAGE
                   WHERE REFERENCED_TABLE_SCHEMA=DATABASE()
                   AND LOWER(REFERENCED_TABLE_NAME) IN ('teams','teammanagers','teammemberships')
                   AND NOT (TABLE_SCHEMA=DATABASE() AND LOWER(REFERENCED_TABLE_NAME)='teams'
                     AND LOWER(COLUMN_NAME)='teamid' AND LOWER(TABLE_NAME) IN ('mdrecords','teammemberships','teammanagers'))) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Unexpected foreign key dependency. Inspect before cleanup.';
              END IF;
              IF NOT EXISTS (SELECT 1 FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA=DATABASE()
                  AND LOWER(TABLE_NAME)='mdrecords' AND LOWER(COLUMN_NAME)='teamid'
                  AND LOWER(CONSTRAINT_NAME)='fk_mdrecords_teams_teamid' AND LOWER(REFERENCED_TABLE_NAME)='teams') THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Expected legacy deliverable foreign key missing. Inspect schema.';
              END IF;
              IF EXISTS (SELECT 1 FROM TeamAuditEvents WHERE Action IN ('Legacy team archived','Legacy member archived','Legacy manager archived','Legacy deliverable link archived')) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Legacy archive already present. Inspect for partial cleanup.';
              END IF;

              -- Preserve the old affiliations and ownership links in the existing audit log.
              START TRANSACTION;
              INSERT INTO TeamAuditEvents (TimestampUtc,Username,Action,DetailsJson)
              SELECT UTC_TIMESTAMP(6),COALESCE(u.Username,t.CreatedBy),'Legacy team archived',
                     JSON_OBJECT('Id',t.Id,'Name',t.Name,'NormalizedName',t.NormalizedName,'DepartmentId',t.DepartmentId,
                     'LeadUserId',t.LeadUserId,'Version',t.Version,'CreatedAtUtc',t.CreatedAtUtc,'CreatedBy',t.CreatedBy)
              FROM Teams t LEFT JOIN PortalUsers u ON u.Id=t.LeadUserId;
              INSERT INTO TeamAuditEvents (TimestampUtc,Username,Action,DetailsJson)
              SELECT UTC_TIMESTAMP(6),u.Username,'Legacy member archived',
                     JSON_OBJECT('UserId',m.UserId,'TeamId',m.TeamId,'Version',m.Version)
              FROM TeamMemberships m JOIN PortalUsers u ON u.Id=m.UserId;
              INSERT INTO TeamAuditEvents (TimestampUtc,Username,Action,DetailsJson)
              SELECT UTC_TIMESTAMP(6),u.Username,'Legacy manager archived',
                     JSON_OBJECT('UserId',m.UserId,'TeamId',m.TeamId)
              FROM TeamManagers m JOIN PortalUsers u ON u.Id=m.UserId;
              INSERT INTO TeamAuditEvents (TimestampUtc,Username,Action,DetailsJson)
              SELECT UTC_TIMESTAMP(6),'PMT migration','Legacy deliverable link archived',
                     JSON_OBJECT('Id',Id,'RecordID',RecordID,'TeamId',TeamId,'OwningDepartmentId',OwningDepartmentId)
              FROM MDRecords WHERE TeamId IS NOT NULL;
              COMMIT;

              -- MySQL DDL commits separately; preserve the prior backup until verified.
              ALTER TABLE MDRecords ADD CONSTRAINT FK_MDRecords_Departments_OwningDepartmentId
                FOREIGN KEY (OwningDepartmentId) REFERENCES Departments(Id) ON DELETE RESTRICT;
              ALTER TABLE MDRecords DROP FOREIGN KEY FK_MDRecords_Teams_TeamId;
              ALTER TABLE MDRecords DROP COLUMN TeamId;
              DROP TABLE TeamMemberships;
              DROP TABLE TeamManagers;
              DROP TABLE Teams;
              RENAME TABLE TeamAuditEvents TO ApplicationAuditEvents;
            END
            """, suppressTransaction: true);
        migrationBuilder.Sql("CALL pmt_remove_legacy_teams_20261228();", suppressTransaction: true);
        migrationBuilder.Sql("DROP PROCEDURE pmt_remove_legacy_teams_20261228;", suppressTransaction: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new System.NotSupportedException("Restore the matching backup and application; legacy teams cannot be rebuilt automatically.");
}

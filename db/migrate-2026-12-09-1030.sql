/* ================================================================
   Migration 2026-12-09 10:30 — MandayEntry.Source / SourceRef

   Marks Budget rows pulled from D365 BC by "Get Job Estimate" (Project Detail > Estimate &
   Actual), from the QERP_JobPlanningCostEstimate web service:
     Source    = N'BC' for those rows (NULL = keyed in / imported in the app)
     SourceRef = the BC line key "JobNo|JobTaskNo|JobPlanningLineNo|LineNo", so a later Get
                 updates the same row instead of adding a duplicate.

   Idempotent — safe to run repeatedly.
   Run:  sqlcmd -S <DBSERVER> -d QtmManday -C -i db\migrate-2026-12-09-1030.sql
         (SQL auth: add -U <user> -P <pwd>;  Windows auth: add -E)
   ================================================================ */
:on error exit
/* Azure SQL ไม่รองรับ USE — ต้องระบุฐานข้อมูลตอนเรียก (sqlcmd -d QtmManday) */
IF DB_NAME() IN (N'master', N'tempdb', N'model', N'msdb')
    THROW 50000, N'รันผิดฐานข้อมูล — ใส่ -d QtmManday ตอนเรียก sqlcmd', 1;
GO

PRINT 'MandayEntry.Source / SourceRef';
GO
IF COL_LENGTH(N'dbo.MandayEntry', N'Source') IS NULL
    ALTER TABLE dbo.MandayEntry ADD Source NVARCHAR(20) NULL;
GO
IF COL_LENGTH(N'dbo.MandayEntry', N'SourceRef') IS NULL
    ALTER TABLE dbo.MandayEntry ADD SourceRef NVARCHAR(100) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Manday_SourceRef' AND object_id = OBJECT_ID(N'dbo.MandayEntry'))
    CREATE INDEX IX_Manday_SourceRef ON dbo.MandayEntry(SourceRef);
GO

PRINT 'migrate-2026-12-09-1030: done.';
GO

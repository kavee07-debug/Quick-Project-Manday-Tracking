/* ================================================================
   Migration 2026-12-21 11:33 — RevenueAllocatePlan

   The saved set-up of Revenue Monthly "Calculate Allocate Manday" per period: date range and,
   per job, included or not + people and their % (JSON). One row per period; mandays and the
   day-by-day plan are always recalculated from it, never stored.

   Idempotent — safe to run repeatedly.
   Run:  sqlcmd -S <DBSERVER> -d QtmManday -C -i db\migrate-2026-12-21-1133.sql
         (SQL auth: add -U <user> -P <pwd>;  Windows auth: add -E)
   ================================================================ */
:on error exit
/* Azure SQL ไม่รองรับ USE — ต้องระบุฐานข้อมูลตอนเรียก (sqlcmd -d QtmManday) */
IF DB_NAME() IN (N'master', N'tempdb', N'model', N'msdb')
    THROW 50000, N'รันผิดฐานข้อมูล — ใส่ -d QtmManday ตอนเรียก sqlcmd', 1;
GO

PRINT 'RevenueAllocatePlan';
GO
IF OBJECT_ID(N'dbo.RevenueAllocatePlan', N'U') IS NULL
    CREATE TABLE dbo.RevenueAllocatePlan (
        RevenueMonthId INT            NOT NULL CONSTRAINT PK_RevenueAllocatePlan PRIMARY KEY,
        StartDate      DATE           NULL,
        EndDate        DATE           NULL,
        PayloadJson    NVARCHAR(MAX)  NOT NULL CONSTRAINT DF_RevenueAllocatePlan_Payload DEFAULT (N'[]'),
        UpdatedAt      DATETIME2(0)   NOT NULL
            CONSTRAINT DF_RevenueAllocatePlan_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedBy      NVARCHAR(200)  NULL,
        CONSTRAINT FK_RevenueAllocatePlan_Month FOREIGN KEY (RevenueMonthId)
            REFERENCES dbo.RevenueMonth(RevenueMonthId) ON DELETE CASCADE
    );
GO

PRINT 'migrate-2026-12-21-1133: done.';
GO

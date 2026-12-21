/* ================================================================
   Migration 2026-12-21 10:55 — PositionCostRate

   Unit cost (baht per manday) per resource position (Dev / SA / PM), not split by year or level.
   Master screen "Resource Position Cost Rate"; used by Revenue Monthly "Calculate Allocate
   Manday" to turn the cost still to be booked on a job into mandays per person.

   Idempotent — safe to run repeatedly.
   Run:  sqlcmd -S <DBSERVER> -d QtmManday -C -i db\migrate-2026-12-21-1055.sql
         (SQL auth: add -U <user> -P <pwd>;  Windows auth: add -E)
   ================================================================ */
:on error exit
/* Azure SQL ไม่รองรับ USE — ต้องระบุฐานข้อมูลตอนเรียก (sqlcmd -d QtmManday) */
IF DB_NAME() IN (N'master', N'tempdb', N'model', N'msdb')
    THROW 50000, N'รันผิดฐานข้อมูล — ใส่ -d QtmManday ตอนเรียก sqlcmd', 1;
GO

PRINT 'PositionCostRate';
GO
IF OBJECT_ID(N'dbo.PositionCostRate', N'U') IS NULL
    CREATE TABLE dbo.PositionCostRate (
        Position     NVARCHAR(10)  NOT NULL CONSTRAINT PK_PositionCostRate PRIMARY KEY,
        UnitCostRate DECIMAL(18,2) NOT NULL,
        UpdatedAt    DATETIME2(0)  NOT NULL
            CONSTRAINT DF_PositionCostRate_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedBy    NVARCHAR(200) NULL,
        CONSTRAINT CK_PositionCostRate_Position CHECK (Position IN (N'Dev', N'SA', N'PM')),
        CONSTRAINT CK_PositionCostRate_Rate     CHECK (UnitCostRate > 0)
    );
GO

PRINT 'migrate-2026-12-21-1055: done.';
GO

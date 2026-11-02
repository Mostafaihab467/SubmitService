/* =====================================================================================
   billing_performance.sql  -  Billing worker performance objects (submitServWinCASH)
   Target : database TaxTech_Production, table dbo.EReceipt_Logs_Billing
   Scope  : BILLING ONLY. Nothing here touches dbo.EReceipt_Logs (WinCash) or the existing
            procedures (EReceipt_Logs_ForSubmit*, EReceipt_Logs_Submitted*), so WinCash and the
            old Billing procs keep working exactly as before.
   Safety : idempotent (IF NOT EXISTS / CREATE OR ALTER) - can be re-run.
            The app works BEFORE this script is applied (it falls back to the old Billing procs);
            apply it, then restart the app (or Stop/Start Billing) to pick the new objects up.
   Order  : run the whole file once, top to bottom, in a maintenance window (index builds take
            locks on the table). The optional one-off reset (section 8) is commented out.

   QUOTED_IDENTIFIER / ANSI_NULLS must be ON for filtered indexes (and for every session that
   later writes to this table - SqlClient, SSMS and sqlcmd -I do this by default).
   ===================================================================================== */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

/* -------------------------------------------------------------------------------------
   1. Claim timestamp (metadata-only change, nullable, no default -> instant).
      Used as a lease: a claimed row that never completes can be recognised and released.
   ------------------------------------------------------------------------------------- */
IF COL_LENGTH('dbo.EReceipt_Logs_Billing', 'ClaimedAt') IS NULL
    ALTER TABLE dbo.EReceipt_Logs_Billing ADD ClaimedAt datetime2(3) NULL;
GO

/* -------------------------------------------------------------------------------------
   2. Indexes (all filtered = tiny, cheap to maintain)
   ------------------------------------------------------------------------------------- */

-- 2a. Pending queue: the claim proc can seek the first N pending rows by LogID instead of scanning
--     the clustered index from LogID = 1 over every already-processed row (plan cost was 10.69 at 15k rows
--     and grows linearly with table size). A row leaves this index as soon as IsSendTosubmit becomes 1.
--     NOTE: if SQL Server ever rejects the LOB column in the filter ("ETARequestPayload IS NOT NULL"),
--     drop that single predicate here AND keep it in the proc WHERE (the optimizer can still use the index).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EReceipt_Logs_Billing_Pending'
               AND object_id = OBJECT_ID('dbo.EReceipt_Logs_Billing'))
    CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_Billing_Pending
        ON dbo.EReceipt_Logs_Billing (LogID)
        WHERE IsSendTosubmit = 0 AND SubmitStatus = 1 AND EReceiptSource = 2
          AND EReceiptID > 0 AND ETARequestPayload IS NOT NULL;
GO

-- 2b. Stats: the app counts accepted (SubmitStatus = 2) and failed (SubmitStatus NOT IN (1,2)) for
--     EReceiptSource = 2. This narrow index answers both without key lookups into the clustered index.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EReceipt_Logs_Billing_Status'
               AND object_id = OBJECT_ID('dbo.EReceipt_Logs_Billing'))
    CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_Billing_Status
        ON dbo.EReceipt_Logs_Billing (SubmitStatus)
        WHERE EReceiptSource = 2;
GO

-- 2c. In-flight claims (IsSendTosubmit = 1 AND SubmitStatus = 1): only a few rows at any time.
--     Makes the stale-claim reset (section 7) and the lease checks instant.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EReceipt_Logs_Billing_Claimed'
               AND object_id = OBJECT_ID('dbo.EReceipt_Logs_Billing'))
    CREATE NONCLUSTERED INDEX IX_EReceipt_Logs_Billing_Claimed
        ON dbo.EReceipt_Logs_Billing (ClaimedAt)
        WHERE IsSendTosubmit = 1 AND SubmitStatus = 1;
GO

/* -------------------------------------------------------------------------------------
   3. Table types used by the bulk procedures
   ------------------------------------------------------------------------------------- */
IF TYPE_ID('dbo.BillingSubmitResult') IS NULL
    CREATE TYPE dbo.BillingSubmitResult AS TABLE
    (
        LogID              bigint        NOT NULL PRIMARY KEY,
        EReceiptID         bigint        NOT NULL,
        ETAUUID            nvarchar(max) NULL,
        ETAQRCode          nvarchar(max) NULL,
        ETAResponsePayload nvarchar(max) NULL,
        Error              nvarchar(max) NULL
    );
GO

IF TYPE_ID('dbo.BillingLogIdList') IS NULL
    CREATE TYPE dbo.BillingLogIdList AS TABLE
    (
        LogID bigint NOT NULL PRIMARY KEY
    );
GO

/* -------------------------------------------------------------------------------------
   4. NEW claim proc (slim): returns only the 4 columns the app uses, no table variable,
      no tempdb copy of every payload column, READPAST/UPDLOCK so concurrent callers never
      receive the same rows, ORDER BY LogID, stamps ClaimedAt.
      The existing dbo.EReceipt_Logs_ForSubmit_Billing is NOT changed (the app falls back to it).
      OUTPUT straight to the client is allowed because the table has no (enabled) triggers.
   ------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.EReceipt_Logs_ForSubmit_Billing_Slim
    @CountOfRecoreds int
AS
BEGIN
    SET NOCOUNT ON;

    IF @CountOfRecoreds IS NULL OR @CountOfRecoreds < 1
        RETURN;

    ;WITH CTE AS
    (
        SELECT TOP (@CountOfRecoreds)
               LogID, EReceiptID, EReceiptNumber, ETARequestPayload, IsSendTosubmit, ClaimedAt
        FROM dbo.EReceipt_Logs_Billing WITH (ROWLOCK, READPAST, UPDLOCK)
        WHERE IsSendTosubmit = 0
          AND SubmitStatus   = 1
          AND EReceiptSource = 2
          AND EReceiptID     > 0
          AND ETARequestPayload IS NOT NULL
        ORDER BY LogID ASC
    )
    UPDATE CTE
       SET IsSendTosubmit = 1,
           ClaimedAt      = SYSUTCDATETIME()
    OUTPUT inserted.LogID, inserted.EReceiptID, inserted.EReceiptNumber, inserted.ETARequestPayload;
END
GO

/* -------------------------------------------------------------------------------------
   5. Bulk write-back: ONE call per ETA batch instead of one call per receipt.
      Same semantics as dbo.EReceipt_Logs_Submitted_Billing for every row:
        SubmitStatus = 3 when Error <> '', otherwise 2; ETAUUID / ETAQRCode / Error /
        ETAResponsePayload written to EReceipt_Logs_Billing by LogID, and ETAUUID / ETAQRCode written to
        EReceipt_Basic by EReceiptID. Atomic (one transaction), safe to replay.
   ------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.EReceipt_Logs_Submitted_Billing_Bulk
    @Results dbo.BillingSubmitResult READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    UPDATE l
       SET SubmitStatus       = CASE WHEN ISNULL(r.Error, '') <> '' THEN 3 ELSE 2 END,
           ETAUUID            = r.ETAUUID,
           ETAQRCode          = r.ETAQRCode,
           Error              = ISNULL(r.Error, ''),
           ETAResponsePayload = r.ETAResponsePayload
    FROM dbo.EReceipt_Logs_Billing AS l
    JOIN @Results AS r ON r.LogID = l.LogID
    OPTION (RECOMPILE);

    UPDATE b
       SET ETAUUID   = r.ETAUUID,
           ETAQRCode = r.ETAQRCode
    FROM dbo.EReceipt_Basic AS b
    JOIN @Results AS r ON r.EReceiptID = b.EReceiptID
    OPTION (RECOMPILE);

    COMMIT TRANSACTION;
END
GO

/* -------------------------------------------------------------------------------------
   6. Release claimed rows that were NOT sent to ETA (graceful Stop, ETA outage):
      puts them back to pending. Never touches rows that already have a result.
      Returns the number of rows released.
   ------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.EReceipt_Logs_Release_Billing
    @LogIDs dbo.BillingLogIdList READONLY
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE l
       SET IsSendTosubmit = 0,
           ClaimedAt      = NULL
    FROM dbo.EReceipt_Logs_Billing AS l
    JOIN @LogIDs AS i ON i.LogID = l.LogID
    WHERE l.IsSendTosubmit = 1
      AND l.SubmitStatus   = 1
    OPTION (RECOMPILE);

    SELECT @@ROWCOUNT AS Released;
END
GO

/* -------------------------------------------------------------------------------------
   7. Crash recovery: release rows claimed more than @OlderThanMinutes ago that never completed
      (app crash / power loss / killed process). Only rows stamped by the slim claim proc
      (ClaimedAt IS NOT NULL) are considered, so rows claimed by the OLD proc are never touched.
      The app calls this at every Start with 30 minutes (a chunk is processed in seconds/minutes).
      Returns the number of rows released.
   ------------------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.EReceipt_Logs_ReleaseStale_Billing
    @OlderThanMinutes int = 30
AS
BEGIN
    SET NOCOUNT ON;

    IF @OlderThanMinutes IS NULL OR @OlderThanMinutes < 1
        SET @OlderThanMinutes = 30;

    UPDATE dbo.EReceipt_Logs_Billing
       SET IsSendTosubmit = 0,
           ClaimedAt      = NULL
     WHERE IsSendTosubmit = 1
       AND SubmitStatus   = 1
       AND ClaimedAt IS NOT NULL
       AND ClaimedAt < DATEADD(MINUTE, -@OlderThanMinutes, SYSUTCDATETIME());

    SELECT @@ROWCOUNT AS Released;
END
GO

/* =====================================================================================
   8. ONE-OFF RESET of rows stranded by the old worker (DO NOT RUN BLINDLY)
      As of 2026-11-02 the Billing table had 9,917 rows with IsSendTosubmit = 1 AND SubmitStatus = 1:
      they were claimed by the old fetch proc and never submitted (the worker was stopped), so
      nothing will ever pick them up again.
      Run ONLY when: (a) the Billing worker is stopped on EVERY machine, (b) you have verified with the
      SELECT below that these rows really were never sent to ETA (no ETAUUID / no ETAResponsePayload).
      Review the SELECT first, then uncomment the UPDATE.
   ===================================================================================== */
/*
SELECT COUNT(*) AS StrandedRows
FROM dbo.EReceipt_Logs_Billing
WHERE IsSendTosubmit = 1 AND SubmitStatus = 1 AND EReceiptSource = 2
  AND ISNULL(ETAUUID, '') = '' AND ETAResponsePayload IS NULL;

BEGIN TRANSACTION;

UPDATE dbo.EReceipt_Logs_Billing
   SET IsSendTosubmit = 0,
       ClaimedAt      = NULL
 WHERE IsSendTosubmit = 1 AND SubmitStatus = 1 AND EReceiptSource = 2
   AND ISNULL(ETAUUID, '') = '' AND ETAResponsePayload IS NULL;

SELECT @@ROWCOUNT AS RowsReset;   -- expect about 9,917
-- COMMIT TRANSACTION;            -- uncomment after checking RowsReset
-- ROLLBACK TRANSACTION;          -- ...or roll back
*/
GO

/* =====================================================================================
   oneoff_requeue_unjudged_receipts.sql   (PREPARED, NOT EXECUTED)
   Re-queues Billing receipts that were marked failed with "Unknown response structure" although ETA never
   judged them. Cause: in a 100-receipt request ETA answered ONLY for the receipts that failed validation
   (rejectedDocuments) and returned no entry for the valid ones; the pipeline (commit fb83e7b and before)
   turned every receipt without an entry into a final failure (SubmitStatus 3, empty ETAResponsePayload).
   The new code resubmits such receipts separately instead.

   Identification (read-only checked on 2026-11-03): SubmitStatus = 3, Error = 'Unknown response structure',
   ETAUUID empty, ETAResponsePayload empty, LogID 14213..15001  ->  227 rows, none contains a "Credits" item.
   The ETA responses for their neighbours show acceptedDocuments = null, i.e. none of them was accepted.

   NOT included on purpose: the 562 rows with Error = 'ArrayItemNotValid'. ETA really rejected them
   (negative / "Credits" line items); re-queueing them would be rejected again.

   RUN ONLY with the Billing worker stopped on every machine and after the fixed build is installed.
   ===================================================================================== */
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

-- 1) Review
SELECT COUNT(*) AS RowsToRequeue, MIN(LogID) AS MinLogID, MAX(LogID) AS MaxLogID
FROM dbo.EReceipt_Logs_Billing
WHERE EReceiptSource = 2
  AND SubmitStatus = 3
  AND Error = 'Unknown response structure'
  AND ISNULL(ETAUUID, '') = ''
  AND ISNULL(CAST(ETAResponsePayload AS nvarchar(10)), '') = '';
GO

-- 2) Re-queue (back to pending, ETA columns NULL as for never-submitted rows)
/*
BEGIN TRANSACTION;

UPDATE dbo.EReceipt_Logs_Billing
   SET SubmitStatus       = 1,
       IsSendTosubmit     = 0,
       Error              = NULL,
       ETAUUID            = NULL,
       ETAQRCode          = NULL,
       ETAResponsePayload = NULL
 WHERE EReceiptSource = 2
   AND SubmitStatus = 3
   AND Error = 'Unknown response structure'
   AND ISNULL(ETAUUID, '') = ''
   AND ISNULL(CAST(ETAResponsePayload AS nvarchar(10)), '') = '';

SELECT @@ROWCOUNT AS RowsRequeued;   -- expect 227
-- COMMIT TRANSACTION;
-- ROLLBACK TRANSACTION;
*/
GO

-- 3) Info only: genuinely rejected receipts (not re-queued) - negative values / "Credits" items
SELECT COUNT(*) AS RejectedByEta_ArrayItemNotValid
FROM dbo.EReceipt_Logs_Billing
WHERE EReceiptSource = 2 AND SubmitStatus = 3 AND Error LIKE 'ArrayItemNotValid%';
GO
/* =====================================================================================
   oneoff_revert_type_initializer_failures.sql   (PREPARED, NOT EXECUTED)
   Reverts Billing rows damaged by the run that failed with
     "Unexpected error: The type initializer for '...BillingEtaClient' threw an exception."
   (static-initializer bug in BillingEtaClient, fixed in the same commit as this file).

   What that run did to a row (nothing was ever sent to ETA):
     Error = the text above, ETAUUID = '', ETAQRCode = '', ETAResponsePayload = ''  (all were NULL before),
     and IsSendTosubmit = 1 (claimed). Depending on what you did afterwards SubmitStatus is 1 or 3.
   EReceipt_Basic.ETAUUID / ETAQRCode were also written as '' - they were already empty before the run
   (verified read-only on untouched rows), so there is nothing to restore there.

   Rows are identified ONLY by the exact error text, and only if they were never accepted (SubmitStatus <> 2)
   and carry no UUID returned by ETA. Rows that were resubmitted successfully afterwards (SubmitStatus = 2)
   are not touched.

   RUN ONLY WHEN the Billing worker is stopped on every machine. Review the SELECT, then run the UPDATE
   inside the transaction and COMMIT after checking RowsReverted.
   ===================================================================================== */
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

-- 1) Review: what would be reverted
SELECT SubmitStatus, IsSendTosubmit, COUNT(*) AS Rows_, MIN(LogID) AS MinLogID, MAX(LogID) AS MaxLogID
FROM dbo.EReceipt_Logs_Billing
WHERE EReceiptSource = 2
  AND SubmitStatus <> 2
  AND Error LIKE 'Unexpected error: The type initializer for %BillingEtaClient% threw an exception.%'
  AND ISNULL(ETAUUID, '') = ''
GROUP BY SubmitStatus, IsSendTosubmit;
GO

-- 2) Revert (back to pending, exactly as before the failed run: Error / ETA* columns NULL)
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
   AND SubmitStatus <> 2
   AND Error LIKE 'Unexpected error: The type initializer for %BillingEtaClient% threw an exception.%'
   AND ISNULL(ETAUUID, '') = '';

SELECT @@ROWCOUNT AS RowsReverted;
-- COMMIT TRANSACTION;     -- after checking RowsReverted against the SELECT above
-- ROLLBACK TRANSACTION;
*/
GO
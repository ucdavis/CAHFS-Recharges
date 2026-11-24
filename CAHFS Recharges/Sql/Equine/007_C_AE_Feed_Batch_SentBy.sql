-- Stores who submitted the batch to AE. dateSent is filled by the app on a successful send.
-- Run on gpare before deploying the app that writes SentBy.

USE [gpare];
GO

IF COL_LENGTH('dbo.C_AE_Feed_Batch', 'SentBy') IS NULL
BEGIN
    ALTER TABLE dbo.C_AE_Feed_Batch
        ADD SentBy nvarchar(128) NULL;
END
GO

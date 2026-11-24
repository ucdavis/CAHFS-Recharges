-- Persists GL vs PPM so journal JSON uses ppmSegmentString / glSegmentString correctly.
-- Run on gparc before deploying the CAEI app that reads DebitSegmentType / CreditSegmentType.
-- Also run Sql/Equine/006_C_AE_Feed_Items_SegmentType.sql on gpare.

USE [gparc];
GO

IF COL_LENGTH('dbo.C_AE_Feed_Items', 'DebitSegmentType') IS NULL
BEGIN
    ALTER TABLE dbo.C_AE_Feed_Items
        ADD DebitSegmentType nvarchar(10) NULL;
END
GO

IF COL_LENGTH('dbo.C_AE_Feed_Items', 'CreditSegmentType') IS NULL
BEGIN
    ALTER TABLE dbo.C_AE_Feed_Items
        ADD CreditSegmentType nvarchar(10) NULL;
END
GO

-- Backfill existing rows (same rules as CoaSegmentClassifier / load proc)
UPDATE dbo.C_AE_Feed_Items
SET
    DebitSegmentType = CASE
        WHEN DebitChartString IS NULL OR LTRIM(RTRIM(DebitChartString)) = '' THEN NULL
        WHEN UPPER(LEFT(LTRIM(DebitChartString), 5)) = 'ERROR' THEN NULL
        WHEN UPPER(LEFT(LTRIM(DebitChartString), 3)) = 'GL-' THEN 'GL'
        WHEN UPPER(LEFT(LTRIM(DebitChartString), 3)) = 'PPM'
          OR UPPER(LEFT(LTRIM(DebitChartString), 2)) IN ('SP', 'CP', 'FP') THEN 'PPM'
        WHEN DebitChartString LIKE '[0-9][0-9][0-9][0-9A-Ba-b]-%' THEN 'GL'
        WHEN LEFT(REPLACE(LTRIM(DebitChartString), '-', ''), 1) LIKE '[^0-9]' THEN 'PPM'
        ELSE 'GL'
    END,
    CreditSegmentType = CASE
        WHEN CreditChartString IS NULL OR LTRIM(RTRIM(CreditChartString)) = '' THEN NULL
        WHEN UPPER(LEFT(LTRIM(CreditChartString), 5)) = 'ERROR' THEN NULL
        WHEN UPPER(LEFT(LTRIM(CreditChartString), 3)) = 'GL-' THEN 'GL'
        WHEN UPPER(LEFT(LTRIM(CreditChartString), 3)) = 'PPM'
          OR UPPER(LEFT(LTRIM(CreditChartString), 2)) IN ('SP', 'CP', 'FP') THEN 'PPM'
        WHEN CreditChartString LIKE '[0-9][0-9][0-9][0-9A-Ba-b]-%' THEN 'GL'
        WHEN LEFT(REPLACE(LTRIM(CreditChartString), '-', ''), 1) LIKE '[^0-9]' THEN 'PPM'
        ELSE 'GL'
    END
WHERE DebitSegmentType IS NULL OR CreditSegmentType IS NULL;
GO

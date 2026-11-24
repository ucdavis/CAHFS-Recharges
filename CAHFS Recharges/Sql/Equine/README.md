# Equine (`gpare`) AE feed load

## Daily month-slice batches (current)

Proc: `dbo.C_Load_AE_Feed_Tables_Weekly_V2` (see `004_C_Load_AE_Feed_Tables_Weekly_V2_Daily.sql`)

Same slice rules as CAHFS: **1–7, 8–14, 15–21, 22–28, 29–EOM**.

| Difference from CAHFS | Value |
|-----------------------|--------|
| Database | `gpare` |
| Activity / chart | **VHFS501** |
| Journal name | `Equine sales {start} to {end}` |
| Filter / line date | **POSTEDDT** |
| History | HISTORY + OPEN (same as validated CAHFS) |
| Returns | SOPTYPE=4 / negative → reverse COA + positive `ABS(amount)` + `ABS(quantity)` |
| Internals | CUSTCLAS = **I** only (`U` = IOC; excluded) |
| Accession | `SOP10106.USERDEF1` |
| Prior-day reload | Daily `EXEC` (no `@AsOfDate`) also reloads **yesterday’s** unsent slice (late posts on slice-end days) |

## Deploy order on `gpare`

1. `001_C_AE_Feed_Items_AccessionNumber.sql`
2. `003_C_AE_Feed_Batch_WeekDates.sql`
3. `006_C_AE_Feed_Items_SegmentType.sql` (Debit/CreditSegmentType + backfill)
4. `007_C_AE_Feed_Batch_SentBy.sql` (SentBy; app writes dateSent + SentBy on successful AE send)
5. `004_C_Load_AE_Feed_Tables_Weekly_V2_Daily.sql`
6. `005_SQLAgent_CAEI_Equine_AE_Feed_Daily.sql` (SQL Agent job — 1:15 AM local; change job owner from `sa`)

`002_…INSERT_block.sql` is superseded by `004` for full daily behavior.

### Prod schedule (Pacific / server local)

| Time | What |
|------|------|
| 1:15 AM | This Agent job — load current month-slice |
| 2:00 AM | Hangfire `DailyCoaValidation` (app) |
| Manual | AE send in CAEI UI |

## Backfill (no proc change) — May → today

```sql
USE [gpare];
GO

DECLARE @from date = '2026-05-01';
DECLARE @to   date = CAST(GETDATE() AS date);
DECLARE @d    date = @from;
DECLARE @sliceEnd date;

WHILE @d <= @to
BEGIN
    SET @sliceEnd =
        CASE
            WHEN DAY(@d) BETWEEN 1  AND 7  THEN DATEFROMPARTS(YEAR(@d), MONTH(@d), 7)
            WHEN DAY(@d) BETWEEN 8  AND 14 THEN DATEFROMPARTS(YEAR(@d), MONTH(@d), 14)
            WHEN DAY(@d) BETWEEN 15 AND 21 THEN DATEFROMPARTS(YEAR(@d), MONTH(@d), 21)
            WHEN DAY(@d) BETWEEN 22 AND 28 THEN DATEFROMPARTS(YEAR(@d), MONTH(@d), 28)
            ELSE EOMONTH(@d)
        END;

    IF @sliceEnd > @to SET @sliceEnd = @to;

    PRINT CONCAT('Equine slice as-of ', CONVERT(char(10), @sliceEnd, 120));
    EXEC dbo.C_Load_AE_Feed_Tables_Weekly_V2 @AsOfDate = @sliceEnd;

    SET @d =
        CASE
            WHEN DAY(@sliceEnd) = 7  THEN DATEADD(DAY, 1, @sliceEnd)
            WHEN DAY(@sliceEnd) = 14 THEN DATEADD(DAY, 1, @sliceEnd)
            WHEN DAY(@sliceEnd) = 21 THEN DATEADD(DAY, 1, @sliceEnd)
            WHEN DAY(@sliceEnd) = 28 THEN DATEADD(DAY, 1, @sliceEnd)
            ELSE DATEADD(DAY, 1, EOMONTH(@sliceEnd))
        END;
END;
GO
```

## Daily job

```sql
EXEC dbo.C_Load_AE_Feed_Tables_Weekly_V2;  -- current slice only
```

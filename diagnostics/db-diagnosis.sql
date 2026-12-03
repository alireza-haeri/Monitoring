/* ============================================================================
   Web.Monitoring DB diagnosis — READ-ONLY
   ----------------------------------------------------------------------------
   Run this in SSMS / Azure Data Studio / the databaseasp.net query console
   against: monitoring @ monitoring.public.databaseasp.net
   Then send the full output back for analysis.

   Nothing in this script writes, alters or deletes anything.
   The OPTIONAL cleanup section at the very bottom is commented out on purpose.
   ============================================================================ */
SET NOCOUNT ON;
GO

/* ---- 1) Engine version & edition ---------------------------------------- */
SELECT @@VERSION AS VersionInfo;
SELECT SERVERPROPERTY('Edition')        AS Edition,
       SERVERPROPERTY('ProductVersion') AS ProductVersion,
       SERVERPROPERTY('EngineEdition')  AS EngineEdition;
GO

/* ---- 2) Database files: current size, growth, MAX SIZE -------------------
   This answers "what exactly is the 1 GB cap" and how the log file sits.   */
SELECT name, type_desc,
       size/128.0 AS CurrentMB,
       CASE WHEN is_percent_growth = 1 THEN CAST(growth AS varchar(10)) + ' %'
            ELSE CAST(growth/128.0 AS varchar(20)) + ' MB' END AS Growth,
       CASE WHEN max_size = -1 THEN 'UNLIMITED'
            ELSE CAST(max_size/128.0 AS varchar(20)) + ' MB' END AS MaxSizeMB,
       is_read_only
FROM sys.database_files
ORDER BY type_desc;
GO

/* ---- 3) Database properties (recovery model matters for deletes) --------- */
SELECT name, recovery_model_desc, state_desc, is_auto_shrink_on,
       is_read_only, collation_name
FROM sys.databases
WHERE database_id = DB_ID();
GO

/* ---- 4) Per-table size and row count ------------------------------------- */
SELECT t.name AS TableName,
       SUM(p.rows)                    AS RowCount,
       SUM(a.total_pages)*8.0/1024    AS TotalMB,
       SUM(a.used_pages)*8.0/1024     AS UsedMB
FROM sys.tables t
JOIN sys.partitions p    ON t.object_id = p.object_id AND p.index_id IN (0,1)
JOIN sys.allocation_units a ON p.partition_id = a.container_id
GROUP BY t.name
ORDER BY TotalMB DESC;
GO

/* ---- 5) Every table/view that exists -------------------------------------
   Reveals whether compaction created rollup tables (MetricSamplesDaily etc.)
   and whether anything else is eating space.                                */
SELECT name, type_desc, create_date, modify_date
FROM sys.objects
WHERE type IN ('U','V')
ORDER BY name;
GO

/* ---- 6) Indexes per table ------------------------------------------------- */
SELECT t.name AS TableName, i.name AS IndexName, i.type_desc,
       SUM(p.rows) AS RowCount
FROM sys.indexes i
JOIN sys.tables t      ON i.object_id = t.object_id
JOIN sys.partitions p  ON i.object_id = p.object_id AND i.index_id = p.index_id
WHERE i.type > 0
GROUP BY t.name, i.name, i.type_desc
ORDER BY t.name, i.name;
GO

/* ---- 7) HealthChecks overview ---------------------------------------------
   If OldestUtc is recent but the file is 1 GB full, deletes DID happen and
   the space was never reclaimed (shrink problem). If OldestUtc is weeks old,
   compaction never deleted anything.                                         */
SELECT COUNT(*)      AS TotalRows,
       MIN(CheckedAtUtc) AS OldestUtc,
       MAX(CheckedAtUtc) AS NewestUtc,
       DATEDIFF(day, MIN(CheckedAtUtc), MAX(CheckedAtUtc)) AS SpanDays
FROM dbo.HealthChecks;
GO

/* ---- 8) HealthChecks per target ------------------------------------------ */
SELECT Target, COUNT(*) AS Cnt,
       MIN(CheckedAtUtc) AS Oldest, MAX(CheckedAtUtc) AS Newest,
       SUM(CASE WHEN Status = 'Healthy' THEN 1 ELSE 0 END) AS HealthyCnt,
       SUM(CASE WHEN Status <> 'Healthy' THEN 1 ELSE 0 END) AS NotHealthyCnt
FROM dbo.HealthChecks
GROUP BY Target
ORDER BY Target;
GO

/* ---- 9) HealthChecks rows per day ---------------------------------------- */
SELECT CAST(CheckedAtUtc AS date) AS Day, COUNT(*) AS Cnt
FROM dbo.HealthChecks
GROUP BY CAST(CheckedAtUtc AS date)
ORDER BY Day;
GO

/* ---- 10) HealthChecks payload sizes -------------------------------------- */
SELECT AVG(CAST(LEN(Payload) AS float))        AS AvgPayloadChars,
       MAX(LEN(Payload))                       AS MaxPayloadChars,
       SUM(CAST(LEN(Payload) AS float))/1048576.0 AS PayloadTotalMB,
       SUM(CASE WHEN Payload IS NULL THEN 1 ELSE 0 END) AS NullPayloadRows
FROM dbo.HealthChecks;
GO

/* ---- 11) MetricSamples overview ------------------------------------------ */
SELECT COUNT(*)             AS TotalRows,
       MIN(CollectedAtUtc)  AS OldestUtc,
       MAX(CollectedAtUtc)  AS NewestUtc,
       DATEDIFF(day, MIN(CollectedAtUtc), MAX(CollectedAtUtc)) AS SpanDays,
       COUNT(DISTINCT MetricName) AS DistinctFamilies
FROM dbo.MetricSamples;
GO

/* ---- 12) MetricSamples rows per day (the growth curve) -------------------- */
SELECT CAST(CollectedAtUtc AS date) AS Day, COUNT(*) AS Cnt
FROM dbo.MetricSamples
GROUP BY CAST(CollectedAtUtc AS date)
ORDER BY Day;
GO

/* ---- 13) Top metric families by rows + label cardinality ------------------ */
SELECT TOP (40) MetricName, COUNT(*) AS Cnt,
       COUNT(DISTINCT ISNULL(Labels,'(none)')) AS DistinctLabelSets
FROM dbo.MetricSamples
GROUP BY MetricName
ORDER BY Cnt DESC;
GO

/* ---- 14) Rows per scrape (last 24 h): how many rows each 60 s scrape adds - */
SELECT DATEADD(minute, DATEDIFF(minute, 0, CollectedAtUtc), 0) AS ScrapeMinuteUtc,
       COUNT(*) AS Cnt
FROM dbo.MetricSamples
WHERE CollectedAtUtc >= DATEADD(day, -1, SYSUTCDATETIME())
GROUP BY DATEADD(minute, DATEDIFF(minute, 0, CollectedAtUtc), 0)
ORDER BY ScrapeMinuteUtc DESC;
GO

/* ---- 15) Metric type breakdown -------------------------------------------- */
SELECT ISNULL(MetricType,'(null)') AS MetricType,
       COUNT(*) AS Cnt,
       COUNT(DISTINCT MetricName) AS Families
FROM dbo.MetricSamples
GROUP BY MetricType
ORDER BY Cnt DESC;
GO

/* ---- 16) High-cardinality label samples (route / operation labels) -------- */
SELECT TOP (30) MetricName, Labels, COUNT(*) AS Cnt
FROM dbo.MetricSamples
WHERE Labels IS NOT NULL
GROUP BY MetricName, Labels
ORDER BY Cnt DESC;
GO

/* ---- 17) Row split by metric-name prefix ---------------------------------- */
SELECT
  (SELECT COUNT(*) FROM dbo.MetricSamples WHERE MetricName LIKE 'sample_http%')     AS HttpRows,
  (SELECT COUNT(*) FROM dbo.MetricSamples WHERE MetricName LIKE 'sample_db%')       AS DbRows,
  (SELECT COUNT(*) FROM dbo.MetricSamples WHERE MetricName LIKE 'sample_business%') AS BusinessRows,
  (SELECT COUNT(*) FROM dbo.MetricSamples WHERE MetricName LIKE 'sample_otp%')      AS OtpRows,
  (SELECT COUNT(*) FROM dbo.MetricSamples
    WHERE MetricName NOT LIKE 'sample_http%' AND MetricName NOT LIKE 'sample_db%'
      AND MetricName NOT LIKE 'sample_business%' AND MetricName NOT LIKE 'sample_otp%') AS OtherRows;
GO

/* ---- 18) Transaction log space (may need permissions; error is fine) ------ */
BEGIN TRY
    DBCC SQLPERF(LOGSPACE);
END TRY
BEGIN CATCH
    SELECT 'DBCC SQLPERF not permitted: ' + ERROR_MESSAGE() AS Note;
END CATCH;
GO

/* ---- 19) Database-level space summary ------------------------------------- */
BEGIN TRY
    EXEC sp_spaceused;
END TRY
BEGIN CATCH
    SELECT 'sp_spaceused not permitted: ' + ERROR_MESSAGE() AS Note;
END CATCH;
GO

/* ---- 20) Newest rows of each table (sanity: is the monitor still writing?) - */
SELECT TOP (10) Id, CollectedAtUtc, MetricName, LEFT(ISNULL(Labels,''),80) AS Labels, Value
FROM dbo.MetricSamples
ORDER BY CollectedAtUtc DESC, Id DESC;
GO
SELECT TOP (10) Id, CheckedAtUtc, Target, Status, HttpStatusCode, DurationMs,
       LEN(Payload) AS PayloadChars
FROM dbo.HealthChecks
ORDER BY CheckedAtUtc DESC, Id DESC;
GO

/* ---- 21) COMPACTION EVIDENCE ---------------------------------------------
   The deployed build (monitoring 9 nov.zip) adds an IsCompacted BIT column
   and a DataCompactionService that rolls raw rows up into hourly buckets.
   These queries prove whether that service ever ran successfully.
   Written with dynamic SQL so they do not error when the column is absent.  */
SELECT COL_LENGTH(N'dbo.MetricSamples', N'IsCompacted') AS MetricsIsCompactedCol,
       COL_LENGTH(N'dbo.HealthChecks',  N'IsCompacted') AS HealthIsCompactedCol;
GO
IF COL_LENGTH(N'dbo.MetricSamples', N'IsCompacted') IS NOT NULL
BEGIN
    DECLARE @sqlM nvarchar(max) = N'
        SELECT COUNT(*) AS TotalRows,
               SUM(CASE WHEN IsCompacted = 1 THEN 1 ELSE 0 END) AS CompactedRows,
               MIN(CASE WHEN IsCompacted = 1 THEN CollectedAtUtc END) AS FirstCompactedUtc,
               MAX(CASE WHEN IsCompacted = 1 THEN CollectedAtUtc END) AS LastCompactedUtc
        FROM dbo.MetricSamples;';
    EXEC sp_executesql @sqlM;
END
GO
IF COL_LENGTH(N'dbo.HealthChecks', N'IsCompacted') IS NOT NULL
BEGIN
    DECLARE @sqlH nvarchar(max) = N'
        SELECT COUNT(*) AS TotalRows,
               SUM(CASE WHEN IsCompacted = 1 THEN 1 ELSE 0 END) AS CompactedRows,
               MIN(CASE WHEN IsCompacted = 1 THEN CheckedAtUtc END) AS FirstCompactedUtc,
               MAX(CASE WHEN IsCompacted = 1 THEN CheckedAtUtc END) AS LastCompactedUtc
        FROM dbo.HealthChecks;';
    EXEC sp_executesql @sqlH;
END
GO
/* Interpretation guide:
   - MetricsIsCompactedCol = NULL  -> the deployed compaction build NEVER touched
     this database (service not running / never registered / crashed at startup).
   - CompactedRows = 0             -> compaction ran but never completed a run.
   - CompactedRows > 0             -> compaction completed at least once; check
     LastCompactedUtc against your RunAtHourUtc schedule to see if it kept running. */
GO

/* ============================================================================
   OPTIONAL EMERGENCY RECOVERY — DO NOT RUN until the diagnosis above is back.
   Uncomment step by step, run ONE batch at a time, watch the clock.
   ----------------------------------------------------------------------------
   -- A) Delete old metric rows in batches (adjust the cutoff and batch size):
   -- WHILE 1 = 1
   -- BEGIN
   --     DELETE TOP (20000) FROM dbo.MetricSamples
   --     WHERE CollectedAtUtc < DATEADD(day, -7, SYSUTCDATETIME());
   --     IF @@ROWCOUNT = 0 BREAK;
   --     WAITFOR DELAY '00:00:01';   -- let the log breathe
   -- END

   -- B) Same for HealthChecks:
   -- WHILE 1 = 1
   -- BEGIN
   --     DELETE TOP (5000) FROM dbo.HealthChecks
   --     WHERE CheckedAtUtc < DATEADD(day, -3, SYSUTCDATETIME());
   --     IF @@ROWCOUNT = 0 BREAK;
   --     WAITFOR DELAY '00:00:01';
   -- END

   -- C) Reclaim the file space (may be disabled on the free host; it defrags
   --    the file — acceptable here because the data is disposable):
   -- DBCC SHRINKFILE (N'monitoring', 512);   -- use the real data file name from query 2
   ============================================================================ */
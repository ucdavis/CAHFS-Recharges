using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CAHFS_Recharges.Models;
using CAHFS.GraphQl;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CAHFS_Recharges.Services
{
    /// Journal upload service supporting both CAHFS and EQUINE integrations.
    /// Uses IIntegrationDbResolver to route to the correct database.
    public sealed class AggieEnterpriseJournalUploadService
    {
        private const string JournalCategoryName = "UCD Recharge";

        private readonly IIntegrationDbResolver _dbResolver;
        private readonly IAggieEnterpriseClient _ae;
        private readonly AggieEnterpriseSendGatekeeper _gatekeeper;
        private readonly ILogger<AggieEnterpriseJournalUploadService> _log;
        private readonly IAeHttpTraceStore _trace;

        public AggieEnterpriseJournalUploadService(
            IIntegrationDbResolver dbResolver,
            IAggieEnterpriseClient ae,
            AggieEnterpriseSendGatekeeper gatekeeper,
            ILogger<AggieEnterpriseJournalUploadService> log,
            IAeHttpTraceStore trace)
        {
            _dbResolver = dbResolver;
            _ae = ae;
            _gatekeeper = gatekeeper;
            _log = log;
            _trace = trace;
        }

        // Integration-specific configuration
        private static string GetBoundaryAppName(IntegrationType integration) => "UCD CAHFS Billing";

        private static string GetJournalSourceName(IntegrationType integration) => "UCD CAHFS Billing";

        private static string GetJournalPrefix(IntegrationType integration) => integration.ToString();

        private static string GetDefaultLineDescription(IntegrationType integration) => integration switch
        {
            IntegrationType.EQUINE => "EQUINE Billing",
            _ => "CAHFS Billing"
        };

        // Preview + Download JSON
        public async Task<PreviewResult> BuildPreviewAsync(Guid batchId, IntegrationType integration, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var feedItems = _dbResolver.GetFeedItems(integration);

            var items = await feedItems
                .AsNoTracking()
                .Where(i => i.BatchID == batchId && !i.DoNotInclude)
                .ToListAsync(ct);

            var itemCount = items.Count;
            var lineCount = itemCount * 2;

            var total = items.Sum(i => i.TotalCharge);
            var debitTotal = total;
            var creditTotal = total;

            // using 2-decimal compare to avoid tiny rounding noise
            var isBalanced = Math.Round(debitTotal, 2) == Math.Round(creditTotal, 2);

            return new PreviewResult(itemCount, lineCount, debitTotal, creditTotal, isBalanced);
        }

        public async Task<string> BuildPayloadJsonAsync(Guid batchId, IntegrationType integration, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var feedBatches = _dbResolver.GetFeedBatches(integration);
            var feedItems = _dbResolver.GetFeedItems(integration);

            var batch = await feedBatches
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.BatchID == batchId, ct);

            if (batch == null)
                return "{ \"error\": \"Batch not found.\" }";

            var items = await feedItems
                .AsNoTracking()
                .Where(i => i.BatchID == batchId && !i.DoNotInclude)
                .OrderBy(i => i.TransactionDate)
                .ThenBy(i => i.RecordID)
                .ToListAsync(ct);

            if (items.Count == 0)
                return "{ \"error\": \"No items found for this batch.\" }";

            var requestInput = BuildRequest(batch, items, integration);
            return SerializeRequest(requestInput);
        }

        public async Task<bool> HasSentPayloadAsync(Guid batchId, IntegrationType integration, CancellationToken ct = default)
        {
            try
            {
                return await _dbResolver.GetJournalPayloads(integration)
                    .AsNoTracking()
                    .AnyAsync(p => p.BatchID == batchId, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Journal payload lookup failed for batch {BatchId}.", batchId);
                return false;
            }
        }

        public async Task<string?> TryGetLatestSentPayloadAsync(Guid batchId, IntegrationType integration, CancellationToken ct = default)
        {
            try
            {
                return await _dbResolver.GetJournalPayloads(integration)
                    .AsNoTracking()
                    .Where(p => p.BatchID == batchId)
                    .OrderByDescending(p => p.SentUtc)
                    .Select(p => p.PayloadJson)
                    .FirstOrDefaultAsync(ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Journal payload read failed for batch {BatchId}.", batchId);
                return null;
            }
        }

        // Send to AE (Gatekeep + Build + glJournalRequest mutation)

        public async Task<SendResult> SendBatchAsync(Guid batchId, IntegrationType integration, string? sentBy = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var feedBatches = _dbResolver.GetFeedBatches(integration);
            var feedItems = _dbResolver.GetFeedItems(integration);

            // 1) Gatekeeping
            var gate = await _gatekeeper.CanSendBatchAsync(batchId, integration, ct);
            if (!gate.CanSend)
                return new SendResult(false, gate.Message, null);

            // 2) Load batch + items
            var batch = await feedBatches.FirstOrDefaultAsync(b => b.BatchID == batchId, ct);
            if (batch == null)
                return new SendResult(false, "Batch not found.", null);

            var items = await feedItems
                .Where(i => i.BatchID == batchId && !i.DoNotInclude)
                .OrderBy(i => i.TransactionDate)
                .ThenBy(i => i.RecordID)
                .ToListAsync(ct);

            if (items.Count == 0)
                return new SendResult(false, "No items found for this batch.", null);

            // 3) Build request input and keep the exact JSON that will be posted
            var requestInput = BuildRequest(batch, items, integration);
            var payloadJson = SerializeRequest(requestInput);
            await TrySaveSentPayloadAsync(batch.BatchID, payloadJson, integration, ct);

            // 4) Call mutation
            try
            {
                var op = await _ae.GlJournalRequest.ExecuteAsync(requestInput, ct);

                var gqlErrorsText = JoinGraphQlErrors(op.Errors);

                var data = op.Data?.GlJournalRequest;
                if (data == null)
                {
                    // Prefer full HTTP exchange (status + body). GraphQL "400: Bad Request" alone is not enough.
                    var last = _trace.GetLastError();
                    var httpDetail = last == null ? null : last.ToMultilineText();

                    batch.AERequestStatus = "Error";
                    batch.ErrorDetail = BuildNoDataErrorDetail(httpDetail, gqlErrorsText);

                    await _dbResolver.SaveChangesAsync(integration, ct);
                    return new SendResult(false, batch.ErrorDetail ?? "AE returned no data.", null);
                }

                var reqId = data.RequestStatus.RequestId;
                batch.AEConsumerRequestID = reqId;

                var statusText = data.RequestStatus.RequestStatus.ToString();
                batch.AERequestStatus = string.IsNullOrWhiteSpace(statusText) ? "Pending" : statusText;

                var validationErrorText = NormalizeErrorMessages(data.ValidationResults?.ErrorMessages);
                var requestStatusErrText = NormalizeErrorMessages(data.RequestStatus.ErrorMessages);
                var processingErrText = NormalizeErrorMessages(data.ProcessingResult?.ErrorMessages);

                batch.ErrorDetail =
                    !string.IsNullOrWhiteSpace(validationErrorText) ? validationErrorText :
                    !string.IsNullOrWhiteSpace(processingErrText) ? processingErrText :
                    !string.IsNullOrWhiteSpace(requestStatusErrText) ? requestStatusErrText :
                    (!string.IsNullOrWhiteSpace(gqlErrorsText) ? gqlErrorsText : null);

                if (data.ValidationResults != null && data.ValidationResults.Valid == false)
                    batch.AERequestStatus = "Error";
                else if (batch.AEConsumerRequestID.GetValueOrDefault() != Guid.Empty)
                {
                    if (batch.DateSent == null)
                    {
                        var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
                        batch.DateSent = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, pacific);
                    }
                    if (string.IsNullOrWhiteSpace(batch.SentBy) && !string.IsNullOrWhiteSpace(sentBy))
                    {
                        var name = sentBy.Trim();
                        batch.SentBy = name.Length <= 128 ? name : name.Substring(0, 128);
                    }
                }

                await _dbResolver.SaveChangesAsync(integration, ct);

                var ok = !(data.ValidationResults?.Valid == false);
                var msg = batch.AERequestStatus.Equals("Error", StringComparison.OrdinalIgnoreCase)
                    ? (batch.ErrorDetail ?? "AE validation failed.")
                    : "Submitted to Aggie Enterprise successfully (Pending).";

                return new SendResult(ok, msg, reqId);
            }
            catch (Exception ex)
            {
                var last = _trace.GetLastError();
                var httpDetail = last == null ? null : last.ToMultilineText();

                batch.AERequestStatus = "Error";
                batch.ErrorDetail =
                    !string.IsNullOrWhiteSpace(httpDetail)
                        ? httpDetail
                        : ex.ToString();   // full stack trace if no HTTP trace exists

                await _dbResolver.SaveChangesAsync(integration, ct);
                return new SendResult(false, batch.ErrorDetail ?? "AE call failed.", null);
            }
        }

        // Poll Status (glJournalRequestStatus query)

        public async Task<StatusResult> CheckStatusAsync(Guid batchId, IntegrationType integration, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var feedBatches = _dbResolver.GetFeedBatches(integration);

            var batch = await feedBatches.FirstOrDefaultAsync(b => b.BatchID == batchId, ct);
            if (batch == null)
                return new StatusResult(false, "Batch not found.", null);

            if (batch.AEConsumerRequestID == null)
                return new StatusResult(false, "This batch has no AEConsumerRequestID yet (not submitted).", null);

            var op = await _ae.GlJournalRequestStatus.ExecuteAsync(batch.AEConsumerRequestID.Value, ct);

            var gqlErrorsText = JoinGraphQlErrors(op.Errors);

            var data = op.Data?.GlJournalRequestStatus;
            if (data == null)
                return new StatusResult(false,
                    string.IsNullOrWhiteSpace(gqlErrorsText)
                        ? "AE returned no status data."
                        : $"AE returned no status data. GraphQL: {gqlErrorsText}",
                    batch.AEConsumerRequestID);

            var requestRaw = data.RequestStatus.RequestStatus.ToString();
            var processingRaw = data.ProcessingResult?.Status;
            batch.AERequestStatus = ResolveStoredStatus(
                requestRaw,
                processingRaw,
                data.RequestStatus.ProcessedDateTime != null,
                data.ValidationResults?.Valid);

            var validationErr = NormalizeErrorMessages(data.ValidationResults?.ErrorMessages);
            var processingErr = NormalizeErrorMessages(data.ProcessingResult?.ErrorMessages);
            var requestErr = NormalizeErrorMessages(data.RequestStatus.ErrorMessages);

            batch.ErrorDetail =
                !string.IsNullOrWhiteSpace(validationErr) ? validationErr :
                !string.IsNullOrWhiteSpace(processingErr) ? processingErr :
                !string.IsNullOrWhiteSpace(requestErr) ? requestErr :
                (!string.IsNullOrWhiteSpace(gqlErrorsText) ? gqlErrorsText : null);

            await _dbResolver.SaveChangesAsync(integration, ct);

            return new StatusResult(true,
                $"AE Status: {batch.AERequestStatus} (request={requestRaw}, processing={processingRaw ?? "none"})",
                batch.AEConsumerRequestID);
        }

        // Build Request (Header + Payload)

        private GlJournalRequestInput BuildRequest(FeedBatch batch, List<FeedItem> items, IntegrationType integration)
        {
            //var acctDt = (batch.AETransactionDate ?? batch.DateSent ?? DateTime.UtcNow).Date;

            // TESTING MODE:
            // Use Pacific Time "today" so AE doesn't see it as a future date
            var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
            var acctDt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, pacific).Date;
            var accountingDate = DateOnly.FromDateTime(acctDt);

            var prefix = GetJournalPrefix(integration);
            var boundaryAppName = GetBoundaryAppName(integration);

            var nowStamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
            var consumerRef = $"Journal Upload {prefix} {nowStamp}";

            var journalSourceName = GetJournalSourceName(integration);

            var header = new ActionRequestHeaderInput
            {
                BoundaryApplicationName = boundaryAppName,
                ConsumerId = boundaryAppName,
                ConsumerNotes = batch.AEConsumnerNotes,
                ConsumerReferenceId = consumerRef,
                ConsumerTrackingId = consumerRef,
                BatchRequest = null
            };

            var journalName = string.IsNullOrWhiteSpace(batch.AEJournalName)
                ? $"{prefix} Journal {acctDt:yyyy-MM-dd}"
                : batch.AEJournalName;

            // journalReference in AE is max 25 chars; your DB column is 50, so enforce 25.
            var journalReference = string.IsNullOrWhiteSpace(batch.AEJournalReference)
                ? $"{prefix}_{acctDt:yyyyMMdd}"
                : batch.AEJournalReference;

            journalReference = SafeTrim(journalReference, 25) ?? $"{prefix}_{acctDt:yyyyMMdd}";

            // IMPORTANT CHANGE:
            // OLD: we were setting AccountingPeriodName from acctDt (can land in closed period and fail validation).
            // var periodName = acctDt.ToString("MMM-yy", CultureInfo.InvariantCulture);
            // AccountingPeriodName = SafeTrim(periodName, 15) ?? periodName,
            //
            // NEW: omit AccountingPeriodName and let AE pick the current open period based on AccountingDate.
            // (Matches manual payload that validated successfully.)
            string? accountingPeriodName = null;

            var payload = new GlJournalInput
            {
                AccountingDate = accountingDate,
                AccountingPeriodName = accountingPeriodName, // keep null
                JournalSourceName = journalSourceName,
                JournalCategoryName = JournalCategoryName,
                JournalName = SafeTrim(journalName, 100) ?? journalName,
                JournalReference = journalReference,
                JournalDescription = SafeTrim(batch.AEJournalDescription ?? journalName, 240)
                    ?? (batch.AEJournalDescription ?? journalName),

                JournalLines = BuildLines(batch, items, acctDt, integration).ToList()
            };

            return new GlJournalRequestInput
            {
                Header = header,
                Payload = payload
            };
        }

        
        private IEnumerable<GlJournalLineInput> BuildLines(FeedBatch batch, List<FeedItem> items, DateTime fallbackDate, IntegrationType integration)
        {
            var lineNo = 1;

            var batchShort12 = batch.BatchID.ToString("N").Substring(0, 12);

            foreach (var i in items)
            {
                var amount = Convert.ToDouble(i.TotalCharge, CultureInfo.InvariantCulture);

                var txDate = (i.TransactionDate == default ? fallbackDate : i.TransactionDate).Date;
                var txDateOnly = DateOnly.FromDateTime(txDate);

                var recordN = i.RecordID.ToString("N");
                var externalId10 = recordN.Substring(0, 10); // <= 10

                var recordShort12 = recordN.Substring(0, 12);
                var externalRef25 = $"{batchShort12}-{recordShort12}"; // 25 total

                // ABS: AE/Glide recon — qty sign must match positive amounts (Joe)
                var udfQty = i.Quantity.HasValue
                    ? Math.Abs(Convert.ToDouble(i.Quantity.Value, CultureInfo.InvariantCulture))
                    : (double?)null;
                var udfUnitPrice = i.UnitPrice.HasValue ? Convert.ToDouble(i.UnitPrice.Value, CultureInfo.InvariantCulture) : (double?)null;
                var udfTotal = Convert.ToDouble(i.TotalCharge, CultureInfo.InvariantCulture);

                var udfTestCode = SafeTrim(i.TestCode, 50);
                var udfTestName = SafeTrim(i.TestName, 50);
                // Accession# = GP SOP10106.USERDEF1 when present; else full Original Doc # (avoid INV00000 truncate)
                // Submitter = StarLIMS folder Submitter (Client_Name); fallback GP Client ID
                var udfFolderNo = SafeTrim(
                    !string.IsNullOrWhiteSpace(i.AccessionNumber)
                        ? i.AccessionNumber
                        : i.OrignalDocNumber,
                    50);
                var udfSubmitterName = SafeTrim(
                    !string.IsNullOrWhiteSpace(i.ClientName) ? i.ClientName : i.ClientID,
                    50);

                var desc = BuildLineDescription(i, integration); // max 100


                // Prefer persisted type from load/validate; do not re-guess SP/CP-only.
                var debitIsPpm = CoaSegmentClassifier.IsPpm(
                    CoaSegmentClassifier.Resolve(i.DebitSegmentType, i.DebitChartString));
                var creditIsPpm = CoaSegmentClassifier.IsPpm(
                    CoaSegmentClassifier.Resolve(i.CreditSegmentType, i.CreditChartString));

                yield return new GlJournalLineInput
                {
                    DebitAmount = amount.ToString("F2", CultureInfo.InvariantCulture),
                    CreditAmount = null,
                    GlSegmentString = debitIsPpm ? null : ToGl11(i.DebitChartString),
                    PpmSegmentString = debitIsPpm ? ToPpmString(i.DebitChartString) : null,
                    PpmComment = null,

                    ExternalSystemIdentifier = externalId10,
                    ExternalSystemReference = externalRef25,

                    Glide = new GlideInput
                    {
                        // NOTE: your generated code has JournalLineNumber as string
                        JournalLineNumber = (lineNo++).ToString(CultureInfo.InvariantCulture),
                        LineDescription = desc,
                        TransactionDate = txDateOnly,

                        UdfNumeric1 = udfQty,
                        UdfNumeric2 = udfUnitPrice,
                        UdfNumeric3 = udfTotal,

                        UdfString1 = udfTestCode,
                        UdfString2 = udfTestName,
                        UdfString3 = udfFolderNo,
                        UdfString4 = udfSubmitterName
                    }
                };

                // CREDIT line
                yield return new GlJournalLineInput
                {
                    DebitAmount = null,
                    CreditAmount = amount.ToString("F2", CultureInfo.InvariantCulture),

                    GlSegmentString = creditIsPpm ? null : ToGl11(i.CreditChartString),
                    PpmSegmentString = creditIsPpm ? ToPpmString(i.CreditChartString) : null,
                    PpmComment = null,

                    ExternalSystemIdentifier = externalId10,
                    ExternalSystemReference = externalRef25,

                    Glide = new GlideInput
                    {
                        JournalLineNumber = (lineNo++).ToString(CultureInfo.InvariantCulture),
                        LineDescription = desc,
                        TransactionDate = txDateOnly,

                        UdfNumeric1 = udfQty,
                        UdfNumeric2 = udfUnitPrice,
                        UdfNumeric3 = udfTotal,

                        UdfString1 = udfTestCode,
                        UdfString2 = udfTestName,
                        UdfString3 = udfFolderNo,
                        UdfString4 = udfSubmitterName
                    }
                };
            }
        }

        // Segment Helpers (type comes from DebitSegmentType/CreditSegmentType via CoaSegmentClassifier)

        private static string? ToGl11(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var cc = raw.Replace("-", "").Trim();

            cc = (cc + new string('0', 59)).Substring(0, 59);

            return
                cc.Substring(0, 4) + "-" +
                cc.Substring(4, 5) + "-" +
                cc.Substring(9, 7) + "-" +
                cc.Substring(16, 6) + "-" +
                cc.Substring(22, 2) + "-" +
                cc.Substring(24, 3) + "-" +
                cc.Substring(27, 10) + "-" +
                cc.Substring(37, 6) + "-" +
                "0000-000000-000000";
        }

        private static string? ToPpmString(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            // Your upstream SQL already formats PPM as hyphen-delimited strings.
            // We just normalize whitespace here.
            // Examples:
            //  - Required Only: FP00000001-TASK01-0000000-000000
            //  - Sponsored:     K300000001-TASK01-0000000-000000-0000000-00000
            return raw.Trim();
        }


        private static string? SafeTrim(string? s, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            return s.Length <= maxLen ? s : s.Substring(0, maxLen);
        }

        private static string BuildLineDescription(FeedItem i, IntegrationType integration)
        {
            var baseText = $"{i.TestCode?.Trim()} {i.TestName?.Trim()}".Trim();
            if (string.IsNullOrWhiteSpace(baseText))
                baseText = GetDefaultLineDescription(integration);

            return baseText.Length <= 100 ? baseText : baseText.Substring(0, 100);
        }

        /// <summary>
        /// AE leaves requestStatus at PENDING while the journal is still queued, then COMPLETE / ERROR.
        /// processingResult.status (SUCCESS, PROCESSED, ERROR) and processedDateTime are filled when Oracle finishes,
        /// sometimes before requestStatus moves off PENDING. Store the short values the rest of the app already uses.
        /// AERequestStatus is nvarchar(10).
        /// </summary>
        private static string ResolveStoredStatus(string? requestStatus, string? processingStatus, bool processed, bool? validationValid)
        {
            if (validationValid == false)
                return "Error";

            var request = NormalizeStatusToken(requestStatus);
            var processing = NormalizeStatusToken(processingStatus);

            if (IsErrorStatus(request) || IsErrorStatus(processing))
                return "Error";

            if (request == "VALIDATED")
                return "Validated";

            if (request == "WARNING")
                return "Warning";

            if (IsSuccessStatus(request) || IsSuccessStatus(processing) || processed)
                return "Complete";

            if (request is "INPROCESS" or "PROCESSING")
                return "Processing";

            return "Pending";
        }

        private static string NormalizeStatusToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";

            return value.Trim().ToUpperInvariant().Replace(" ", "").Replace("_", "");
        }

        private static bool IsErrorStatus(string token) =>
            token is "ERROR" or "REJECTED" or "STALE" or "FAILED" or "FAILURE";

        private static bool IsSuccessStatus(string token) =>
            token is "COMPLETE" or "COMPLETED" or "SUCCESS" or "PROCESSED";

        private static string SerializeRequest(GlJournalRequestInput requestInput)
        {
            var jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
            };

            return JsonSerializer.Serialize(requestInput, jsonOptions);
        }

        private async Task TrySaveSentPayloadAsync(Guid batchId, string payloadJson, IntegrationType integration, CancellationToken ct)
        {
            var payloads = _dbResolver.GetJournalPayloads(integration);
            var row = new JournalPayload
            {
                PayloadID = Guid.NewGuid(),
                BatchID = batchId,
                SentUtc = DateTime.UtcNow,
                PayloadJson = payloadJson
            };
            var entry = payloads.Add(row);

            try
            {
                await _dbResolver.SaveChangesAsync(integration, ct);
            }
            catch (Exception ex)
            {
                entry.State = EntityState.Detached;
                _log.LogWarning(ex,
                    "Could not store journal payload for batch {BatchId}. Send will continue. Run Sql/001_C_AE_Journal_Payload.sql on this integration database.",
                    batchId);
            }
        }

        private static string? NormalizeErrorMessages(string? err)
        {
            if (string.IsNullOrWhiteSpace(err)) return null;
            return err.Trim();
        }

        private static string? NormalizeErrorMessages(IReadOnlyList<string>? list)
        {
            if (list == null || list.Count == 0) return null;
            return string.Join(" | ", list.Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        private static string? JoinGraphQlErrors(IReadOnlyList<StrawberryShake.IClientError>? errors)
        {
            if (errors == null || errors.Count == 0) return null;

            return string.Join(" || ", errors.Select(FormatClientError).Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        private static string FormatClientError(StrawberryShake.IClientError e)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(e.Message))
                parts.Add(e.Message!);
            if (!string.IsNullOrWhiteSpace(e.Code))
                parts.Add($"code={e.Code}");
            if (e.Path is { Count: > 0 })
                parts.Add($"path={string.Join('.', e.Path)}");
            if (e.Exception != null)
                parts.Add($"ex={e.Exception.GetType().Name}: {e.Exception.Message}");
            if (e.Extensions is { Count: > 0 })
            {
                foreach (var kv in e.Extensions)
                    parts.Add($"ext.{kv.Key}={kv.Value}");
            }
            return string.Join("; ", parts);
        }

        private static string BuildNoDataErrorDetail(string? httpDetail, string? gqlErrorsText)
        {
            if (!string.IsNullOrWhiteSpace(httpDetail) && !string.IsNullOrWhiteSpace(gqlErrorsText))
                return $"AE returned no data.\nGraphQL: {gqlErrorsText}\n\n{httpDetail}";
            if (!string.IsNullOrWhiteSpace(httpDetail))
                return httpDetail!;
            if (!string.IsNullOrWhiteSpace(gqlErrorsText))
                return $"AE returned no data. GraphQL: {gqlErrorsText}";
            return "AE returned no data.";
        }

        public sealed record PreviewResult(int ItemCount, int JournalLineCount, decimal DebitTotal, decimal CreditTotal, bool IsBalanced);
        public sealed record SendResult(bool Success, string Message, Guid? RequestId);
        public sealed record StatusResult(bool Success, string Message, Guid? RequestId);
    }
}

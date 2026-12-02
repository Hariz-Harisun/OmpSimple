using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OmpSimple.Email;
using OmpSimple.Models;

namespace OmpSimple;

class Program
{
    private const string Banner = """
      
      
        ███████    ██████   ██████ ███████████      █████████  █████ █████  █████████  ███████████ ██████████ ██████   ██████
      ███░░░░░███ ░░██████ ██████ ░░███░░░░░███    ███░░░░░███░░███ ░░███  ███░░░░░███░█░░░███░░░█░░███░░░░░█░░██████ ██████ 
     ███     ░░███ ░███░█████░███  ░███    ░███   ░███    ░░░  ░░███ ███  ░███    ░░░ ░   ░███  ░  ░███  █ ░  ░███░█████░███ 
    ░███      ░███ ░███░░███ ░███  ░██████████    ░░█████████   ░░█████   ░░█████████     ░███     ░██████    ░███░░███ ░███ 
    ░███      ░███ ░███ ░░░  ░███  ░███░░░░░░      ░░░░░░░░███   ░░███     ░░░░░░░░███    ░███     ░███░░█    ░███ ░░░  ░███ 
    ░░███     ███  ░███      ░███  ░███            ███    ░███    ░███     ███    ░███    ░███     ░███ ░   █ ░███      ░███ 
     ░░░███████░   █████     █████ █████          ░░█████████     █████   ░░█████████     █████    ██████████ █████     █████
       ░░░░░░░    ░░░░░     ░░░░░ ░░░░░            ░░░░░░░░░     ░░░░░     ░░░░░░░░░     ░░░░░    ░░░░░░░░░░ ░░░░░     ░░░░
    BY BIZSMART TECHNOLOGY SDN. BHD.
      
    
      
    """;

    private static int ScreenStartRow;
    private static string InputFolder => Path.Combine(Environment.CurrentDirectory, "input");
    private static string PendingFolder => Path.Combine(Environment.CurrentDirectory, "pending");
    private static string OutputFolder => Path.Combine(Environment.CurrentDirectory, "output");
    private static string LogsFolder => Path.Combine(Environment.CurrentDirectory, "logs");

    private static QueueManager CreateQueue() => new(InputFolder, PendingFolder);

    private static string[] GetInputFiles() => CreateQueue().GetAvailableFiles().ToArray();

    private static void UpdateEmailInputPath(string oldPath, string newPath)
    {
        var options = LoadEmailOptions();
        var jobs = new EmailJobStore(options.JobsPath);
        if (jobs.FindByInputPath(oldPath) is not null)
            jobs.UpdateInputPath(oldPath, newPath);
    }

    private static string MovePartialWorkbookToPending(string inputFile, string partialOutput)
    {
        Directory.CreateDirectory(PendingFolder);
        var pendingPath = Path.Combine(PendingFolder, Path.GetFileName(inputFile));
        if (!string.Equals(Path.GetFullPath(inputFile), Path.GetFullPath(pendingPath), StringComparison.OrdinalIgnoreCase) &&
            File.Exists(pendingPath))
        {
            var stem = Path.GetFileNameWithoutExtension(inputFile);
            var extension = Path.GetExtension(inputFile);
            pendingPath = Path.Combine(PendingFolder, $"{stem}_{DateTime.Now:yyyyMMdd-HHmmss}{extension}");
        }

        File.Copy(partialOutput, pendingPath, overwrite: true);
        if (!string.Equals(Path.GetFullPath(inputFile), Path.GetFullPath(pendingPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(inputFile);
            UpdateEmailInputPath(inputFile, pendingPath);
        }
        return pendingPath;
    }

    static async Task Main(string[] args)
    {
        if (args.Contains("--automation", StringComparer.Ordinal))
        {
            await RunAutomationAsync();
            return;
        }

        if (args.Contains("--probe-mailbox", StringComparer.Ordinal) || args.Contains("--receive-email", StringComparer.Ordinal) || args.Contains("--send-results", StringComparer.Ordinal))
        {
            await RunEmailModeAsync(args);
            return;
        }

        Console.WriteLine(Banner);
        ScreenStartRow = SafeCursorTop() + 1;
        Directory.CreateDirectory(InputFolder);
        Directory.CreateDirectory(PendingFolder);
        Directory.CreateDirectory(OutputFolder);
        Directory.CreateDirectory(LogsFolder);

        var rateTracker = DistributorRateTracker.CreateDefault();
        while (true)
        {
            var choice = PromptForDistributor(rateTracker);
            if (choice == null) return;

            await RunChoiceAsync(choice, rateTracker);
        }
    }

    private static async Task RunAutomationAsync()
    {
        var options = LoadEmailOptions();
        options.Validate();
        Directory.CreateDirectory(InputFolder);
        Directory.CreateDirectory(PendingFolder);
        Directory.CreateDirectory(OutputFolder);
        Directory.CreateDirectory(LogsFolder);

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
            Console.WriteLine("Shutdown requested; finishing the current step...");
        };

        var rateTracker = DistributorRateTracker.CreateDefault();
        await using var receiver = new EmailReceiverService(options);
        Console.WriteLine("OMP automation started.");
        Console.WriteLine($"IMAP IDLE enabled; refresh every {options.IdleRefreshSeconds} seconds. Press Ctrl+C to stop.");

        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                var received = await receiver.RunOnceAsync(shutdown.Token);
                Console.WriteLine($"Email cycle: accepted={received.Accepted}, rejected={received.Rejected}, duplicates={received.Duplicates}");

                Console.WriteLine("Pricing cycle started.");
                await RunLowestPriceSelectionAsync(rateTracker);
                Console.WriteLine("Pricing cycle complete.");
                Console.WriteLine("Result email cycle started.");
                await SendPendingResultsAsync(options, suppressDisabled: true);
                Console.WriteLine("Result email cycle complete.");
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Automation cycle failed; queue preserved: {exception.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(options.PollIntervalSeconds, 5)), shutdown.Token);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    break;
                }
            }

            try
            {
                await receiver.WaitForMailboxChangeAsync(shutdown.Token);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
        }

        Console.WriteLine("OMP automation stopped.");
    }

    private static async Task RunChoiceAsync(string choice, DistributorRateTracker rateTracker)
    {
        ClearScreenBelowHeader();

        if (choice == "4")
            await RunLowestPriceSelectionAsync(rateTracker);
        else
            await ProcessDistributorAsync(choice, rateTracker);

        Console.WriteLine("Press Enter to continue...");
        Console.ReadLine();
        ClearScreenBelowHeader();
    }

    private static int SafeCursorTop()
    {
        try { return Console.CursorTop; }
        catch (IOException) { return 0; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    private static void ClearScreenBelowHeader()
    {
        try
        {
            Console.Clear();
            Console.WriteLine(Banner);
            ScreenStartRow = SafeCursorTop() + 1;
        }
        catch (IOException)
        {
            // The console can disappear while changing screens.
        }
        catch (ArgumentOutOfRangeException)
        {
            // The console can resize between screen transitions.
        }
    }

    private static async Task ProcessDistributorAsync(string distributor, DistributorRateTracker rateTracker)
    {
        var queue = CreateQueue();
        queue.RecoverOrphanedClaims();
        var inputFiles = queue.GetAvailableFiles();
        if (inputFiles.Count == 0)
        {
            Console.WriteLine("No .xlsx files in input/ or pending/");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var distributorClient = DistributorFactory.Create(distributor, http, rateTracker);
        var supplierName = distributorClient.Name;
        using var client = distributorClient.Client;

        var mpnCache = new Dictionary<string, SupplierSearchResult>();
        bool rateLimited = false;
        bool authFailed = false;
        bool anyRateLimitOrAuthFailure = false;
        string? lastRateLimitLimit = null;
        string? lastRateLimitRemaining = null;
        var failureLogPath = Path.Combine(LogsFolder, $"api-failures-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        async Task LogApiFailureAsync(string mpn, SupplierSearchResult result)
        {
            var entry = $"[{DateTime.Now:O}] supplier={supplierName}, mpn={mpn}, status={result.StatusCode}, " +
                        $"rateLimit={result.RateLimitLimit ?? "N/A"}, remaining={result.RateLimitRemaining ?? "N/A"}" +
                        Environment.NewLine + $"response={result.ResponseBody ?? "<empty>"}" + Environment.NewLine + Environment.NewLine;
            await File.AppendAllTextAsync(failureLogPath, entry);
        }

        foreach (var file in inputFiles)
        {
            if (!queue.TryAcquire(file, out var lease))
            {
                Console.WriteLine($"Queue item busy; leaving for another worker: {file}");
                continue;
            }

            using (lease)
            {
            Console.WriteLine($"Processing: {file}");
            var allInputRows = ExcelProcessor.ReadInput(file, file.StartsWith(PendingFolder, StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"  {allInputRows.Count} rows pending");
            var capacity = rateTracker.GetRemainingDailyCalls(supplierName);
            var batch = QuotaBatchPlanner.Select(allInputRows, new Dictionary<string, int> { [supplierName] = capacity });
            var inputRows = batch.Ready;
            var quotaDeferred = batch.Deferred.Count > 0;
            if (quotaDeferred)
                Console.WriteLine($"  Quota safety: processing {inputRows.Count}; deferring {batch.Deferred.Count} row(s) to pending/");

            var outputRows = new List<OutputRow>();
            int found = 0, notFound = 0, skipped = 0, apiCalls = 0;
            var processingClock = Stopwatch.StartNew();
            var processing = ProcessingIndicator.Start();

            try
            {
                foreach (var row in inputRows)
                {
                var outputRow = new OutputRow { Input = row };
                string remarks = "";

                var (cleanedMpn, alternates) = MpnCleaner.Clean(row.Mpn);
                if (string.IsNullOrWhiteSpace(cleanedMpn) ||
                    (supplierName is not ("DigiKey" or "Mouser" or "Element14") && cleanedMpn.StartsWith("SMT;", StringComparison.OrdinalIgnoreCase)))
                {
                    remarks = "Skipped: not a real MPN";
                    skipped++;
                }
                else if (rateLimited)
                {
                    remarks = "Skipped: rate limit";
                    skipped++;
                    anyRateLimitOrAuthFailure = true;
                }
                else if (authFailed)
                {
                    remarks = "Skipped: auth failed";
                    skipped++;
                    anyRateLimitOrAuthFailure = true;
                }
                else
                {
                    SupplierSearchResult result;
                    if (mpnCache.TryGetValue(cleanedMpn, out var cached))
                    {
                        result = cached;
                    }
                    else
                    {
                        result = await client.SearchAsync(cleanedMpn);
                        mpnCache[cleanedMpn] = result;
                        apiCalls++;

                        lastRateLimitLimit = result.RateLimitLimit;
                        lastRateLimitRemaining = result.RateLimitRemaining;

                        var isRateLimit = result.StatusCode == 429 ||
                            (supplierName == "Mouser" && MouserClient.IsRateLimitResponse(result.StatusCode, result.ResponseBody));
                        if (isRateLimit)
                        {
                            await LogApiFailureAsync(cleanedMpn, result);
                            rateLimited = true;
                            remarks = "Skipped: rate limit";
                            skipped++;
                            anyRateLimitOrAuthFailure = true;
                        }
                        else if (result.StatusCode == 401 || result.StatusCode == 403)
                        {
                            await LogApiFailureAsync(cleanedMpn, result);
                            authFailed = true;
                            remarks = "Skipped: auth failed";
                            skipped++;
                            anyRateLimitOrAuthFailure = true;
                        }

                        await Task.Delay(600);
                    }

                    if (!rateLimited && !authFailed)
                    {
                        if (result.Response?.Products.Count > 0)
                        {
                            int qty = int.TryParse(row.Qty, out var q) ? q : 0;
                            var (offer, offerRemarks) = OfferSelector.SelectBest(result.Response!.Products, qty, cleanedMpn, row.Mfg, supplierName);
                            if (offer != null)
                            {
                                outputRow.ChosenOffer = offer;
                                remarks = offerRemarks;
                                if (!string.IsNullOrEmpty(alternates))
                                    remarks = (remarks + "; " + "Alternates: " + alternates).TrimStart(';', ' ');
                                found++;
                            }
                            else
                            {
                                remarks = offerRemarks; // Contains "Not found (closest: ...)" or "No valid offer"
                                notFound++;
                            }
                        }
                        else
                        {
                            remarks = result.StatusCode is 200 or 404 ? "Not found" : $"HTTP {result.StatusCode}";
                            notFound++;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(alternates) && !remarks.Contains("Alternates:"))
                    remarks = (remarks + "; Alternates: " + alternates).TrimStart(';', ' ');

                outputRow.Remarks = remarks;
                outputRows.Add(outputRow);
                }

            if (quotaDeferred)
            {
                foreach (var deferredRow in batch.Deferred)
                    outputRows.Add(new OutputRow { Input = deferredRow, Remarks = "Waiting for quota; will continue from pending/" });
            }

            processing.Dispose();

            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var baseName = Path.GetFileNameWithoutExtension(file);
            var outputName = $"{baseName}_{timestamp}-{supplierName}";
            var jsonPath = Path.Combine(OutputFolder, $"{outputName}.json");
            var xlsxPath = Path.Combine(OutputFolder, $"{outputName}.xlsx");

            // Save JSON first
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(outputRows, jsonOptions));
            Console.WriteLine($"  JSON saved: {jsonPath}");

            // Save Excel
            ExcelProcessor.WriteOutput(file, xlsxPath, outputRows);

            // Keep unfinished work in pending/; email only after the final batch.
            if (File.Exists(jsonPath) && File.Exists(xlsxPath))
            {
                if (quotaDeferred)
                {
                    var pendingPath = MovePartialWorkbookToPending(file, xlsxPath);
                    Console.WriteLine($"  Partial workbook moved to pending: {pendingPath}");
                }
                else if (anyRateLimitOrAuthFailure)
                {
                    var pendingPath = MovePartialWorkbookToPending(file, xlsxPath);
                    Console.WriteLine($"  Partial workbook moved to pending after API limit: {pendingPath}");
                    Console.WriteLine($"  API failure details: {failureLogPath}");
                }
                else
                {
                    RecordEmailResult(file, xlsxPath);
                    await SendPendingResultsAsync(LoadEmailOptions(), suppressDisabled: true);
                    File.Delete(file);
                    Console.WriteLine($"  Input deleted: {file}");
                }
            }
            else
            {
                Console.WriteLine($"  ERROR: Output files missing, input NOT deleted");
            }

            Console.WriteLine($"  Summary: supplier={supplierName}, found={found}, notFound={notFound}, skipped={skipped}, apiCalls={apiCalls}");
            if (supplierName != "DigiKey" &&
                (!string.IsNullOrEmpty(lastRateLimitLimit) || !string.IsNullOrEmpty(lastRateLimitRemaining)))
            {
                Console.WriteLine($"  X-RateLimit-Limit: {lastRateLimitLimit ?? "N/A"}");
                Console.WriteLine($"  X-RateLimit-Remaining: {lastRateLimitRemaining ?? "N/A"}");
            }

            var elapsed = processingClock.Elapsed;
            Console.WriteLine($"  Time processed: {elapsed.TotalSeconds:0.00} seconds");
            }
            finally
            {
                processing.Dispose();
            }
        }
        }

        Console.WriteLine("Done.");
    }

    private static string? PromptForDistributor(DistributorRateTracker rateTracker)
    {
        Console.WriteLine("Select distributor API:");
        Console.WriteLine($"  1. DigiKey {rateTracker.GetRemainingDisplay("DigiKey")}");
        Console.WriteLine($"  2. Mouser {rateTracker.GetRemainingDisplay("Mouser")}");
        Console.WriteLine($"  3. Element14 {rateTracker.GetRemainingDisplay("Element14")}");
        Console.WriteLine("  4. Lowest Price Selection");
        Console.WriteLine("  5. Quit");
        Console.Write("Choice [1/2/3/4/5]: ");
        var choice = Console.ReadLine()?.Trim();
        if (choice == "5")
        {
            Console.WriteLine("Run stopped.");
            return null;
        }

        if (choice is not ("1" or "2" or "3" or "4"))
        {
            Console.WriteLine("Invalid choice. Exiting");
            return null;
        }

        if (choice == "2" && string.IsNullOrWhiteSpace(Credentials.MouserApiKey))
        {
            Console.WriteLine("MouserApiKey missing in C:\\Users\\hariz\\omp-digikey.txt");
            return null;
        }

        if (choice == "3" && string.IsNullOrWhiteSpace(Credentials.Element14ApiKey))
        {
            Console.WriteLine("Element14ApiKey missing in C:\\Users\\hariz\\omp-digikey.txt");
            return null;
        }

        return choice;
    }

    private static async Task RunLowestPriceSelectionAsync(DistributorRateTracker rateTracker)
    {
        var queue = CreateQueue();
        queue.RecoverOrphanedClaims();
        while (queue.GetAvailableFiles().Count > 0)
        {
            var candidate = queue.GetAvailableFiles().FirstOrDefault();
            if (candidate is null || !queue.TryAcquire(candidate, out var lease))
                break;

            bool completed;
            using (lease!)
                completed = await RunLowestPriceSelectionBatchAsync(rateTracker, candidate);

            if (!completed)
                break;
        }
    }

    private static async Task<bool> RunLowestPriceSelectionBatchAsync(DistributorRateTracker rateTracker, string inputFile)
    {
        if (inputFile == null)
        {
            Console.WriteLine("No .xlsx files in input/ or pending/. Returning to menu.");
            return false;
        }

        var allInputRows = ExcelProcessor.ReadInput(inputFile, inputFile.StartsWith(PendingFolder, StringComparison.OrdinalIgnoreCase));
        if (allInputRows.Count == 0)
        {
            Console.WriteLine("Input workbook has no pending quote rows. Returning to menu.");
            return true;
        }

        var quotaByProvider = new Dictionary<string, int>
        {
            ["DigiKey"] = rateTracker.GetRemainingDailyCalls("DigiKey"),
            ["Mouser"] = rateTracker.GetRemainingDailyCalls("Mouser"),
            ["Element14"] = rateTracker.GetRemainingDailyCalls("Element14")
        };
        var batch = QuotaBatchPlanner.Select(allInputRows, quotaByProvider);
        var inputRows = batch.Ready;
        var quotaDeferred = batch.Deferred.Count > 0;
        Console.WriteLine($"Processing lowest price in parallel: {inputFile}");
        Console.WriteLine($"  Rows pending: {allInputRows.Count}; processing now: {inputRows.Count}; deferred: {batch.Deferred.Count}");
        var distributorChoices = new[] { "1", "2", "3" };
        using var progress = LowestPriceProgress.Start(["DigiKey", "Mouser", "Element14"]);
        var distributorTasks = distributorChoices.Select(async choice =>
        {
            var distributorName = DistributorFactory.CreateName(choice);
            try
            {
                var result = await QueryDistributorAsync(choice, inputRows, rateTracker, progress);
                return (Rows: result.Rows, RetryableFailure: result.RetryableFailure, Error: (string?)null);
            }
            catch (Exception ex)
            {
                progress.Finished(distributorName, 0);
                return (Rows: new List<OutputRow>(), RetryableFailure: true, Error: $"  {distributorName} failed: {ex.Message}");
            }
        }).ToArray();

        var distributorResults = await Task.WhenAll(distributorTasks);
        progress.Dispose();
        foreach (var error in distributorResults.Select(result => result.Error).Where(error => error != null))
            Console.WriteLine(error);

        var retryableFailure = distributorResults.Any(result => result.RetryableFailure);
        var distributorRows = distributorResults.Select(result => result.Rows).ToArray();
        var lowestRows = retryableFailure ? [] : LowestPriceSelector.Select(distributorRows);
        var rowsToDefer = retryableFailure ? inputRows.Concat(batch.Deferred).ToList() : batch.Deferred.ToList();
        if (rowsToDefer.Count > 0)
        {
            var processedNumbers = lowestRows.Select(row => row.Input.RowNumber).ToHashSet();
            foreach (var deferredRow in rowsToDefer)
            {
                if (processedNumbers.Contains(deferredRow.RowNumber)) continue;
                lowestRows.Add(new OutputRow { Input = deferredRow, Remarks = "Waiting for quota; will continue from pending/" });
            }
            quotaDeferred = true;
        }
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var baseName = Path.GetFileNameWithoutExtension(inputFile);
        var outputPath = Path.Combine(OutputFolder, $"{baseName}_lowest_price_{timestamp}.xlsx");
        ExcelProcessor.WriteLowestPrice(inputFile, outputPath, lowestRows);
        if (quotaDeferred)
        {
            var pendingPath = MovePartialWorkbookToPending(inputFile, outputPath);
            Console.WriteLine($"Lowest price partial workbook moved to pending: {pendingPath}");
        }
        else
        {
            RecordEmailResult(inputFile, outputPath);
            Console.WriteLine($"Lowest price Excel saved: {outputPath}");
            await SendPendingResultsAsync(LoadEmailOptions(), suppressDisabled: true);
            File.Delete(inputFile);
            Console.WriteLine($"Input deleted: {inputFile}");
        }

        return !quotaDeferred;
    }

    private static EmailReceiverOptions LoadEmailOptions()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddUserSecrets(typeof(Program).Assembly, optional: true)
            .Build();
        var options = configuration.GetSection("EmailReceiver").Get<EmailReceiverOptions>() ?? new EmailReceiverOptions();
        options.Password = configuration["EmailReceiver:Password"];
        var sender = configuration.GetSection("EmailResultSender").Get<EmailResultSenderOptions>();
        if (sender is not null) options.ResultSender = sender;
        options.ResultSender.Password = configuration["EmailResultSender:Password"];
        options.ResolvePaths(Environment.CurrentDirectory);
        return options;
    }

    private static void RecordEmailResult(string inputPath, string resultPath)
    {
        var options = LoadEmailOptions();
        var jobs = new EmailJobStore(options.JobsPath);
        var job = jobs.FindByInputPath(inputPath);
        if (job is null)
        {
            Console.WriteLine($"No email job metadata for input; result email skipped: {inputPath}");
            return;
        }
        jobs.SetResult(job, resultPath);
    }

    private static async Task SendPendingResultsAsync(EmailReceiverOptions options, bool suppressDisabled = false)
    {
        if (!options.ResultSender.Enabled)
        {
            if (!suppressDisabled) Console.WriteLine("Email result sender is disabled.");
            return;
        }

        var jobs = new EmailJobStore(options.JobsPath);
        var pending = jobs.Pending;
        Console.WriteLine($"Pending result emails: {pending.Count}");
        if (pending.Count == 0)
        {
            Console.WriteLine("No result emails pending.");
            return;
        }

        try
        {
            options.ResultSender.Validate();
        }
        catch (InvalidOperationException exception)
        {
            Console.WriteLine($"Result email not sent; will retry after configuration: {exception.Message}");
            return;
        }

        var sender = new EmailResultSender(options.ResultSender);
        foreach (var job in pending)
        {
            if (job.ResultPath is null || !File.Exists(job.ResultPath))
            {
                Console.WriteLine($"Result not found; email remains pending: {job.Job.InputPath}");
                continue;
            }

            try
            {
                await sender.SendAsync(job.Job, job.ResultPath, CancellationToken.None);
                jobs.MarkSent(job);
                Console.WriteLine($"Result emailed to {job.Job.Recipient}; reply-to Message-ID {job.Job.MessageId}; {job.ResultPath}");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Console.WriteLine($"Result email failed; will retry: {exception.Message}");
            }
        }
    }

    private static async Task RunEmailModeAsync(string[] args)
    {
        var options = LoadEmailOptions();

        if (args.Contains("--send-results", StringComparer.Ordinal))
        {
            await SendPendingResultsAsync(options);
            return;
        }

        options.Validate();

        if (args.Contains("--probe-mailbox", StringComparer.Ordinal))
        {
            await using var mailbox = new MailKitMailbox(options, Console.WriteLine);
            using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.MailboxTimeoutSeconds));
            var probeToken = probeTimeout.Token;
            var timer = Stopwatch.StartNew();
            Console.WriteLine($"Mailbox probe started; timeout={options.MailboxTimeoutSeconds}s...");
            try
            {
                await mailbox.ConnectAsync(probeToken);
                Console.WriteLine($"Mailbox connected in {timer.Elapsed.TotalSeconds:F1}s; querying allowed senders...");
                var messages = await mailbox.GetMessagesAsync(options.SenderAllowlist, probeToken);
                Console.WriteLine($"Mailbox query completed in {timer.Elapsed.TotalSeconds:F1}s.");
                var allowed = messages.Where(message => options.SenderAllowlist.Contains(message.Sender, StringComparer.OrdinalIgnoreCase)).ToList();
                Console.WriteLine($"Mailbox messages {messages.Count}; matching sender {allowed.Count}");
                foreach (var message in allowed)
                    foreach (var attachment in message.Attachments.Where(attachment => string.Equals(Path.GetExtension(attachment.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase)))
                        Console.WriteLine($"Mailbox attachment {attachment.FileName} from {message.Sender}");
            }
            catch (OperationCanceledException) when (probeTimeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Mailbox probe exceeded {options.MailboxTimeoutSeconds} seconds.");
            }
            finally
            {
                using var disconnectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await mailbox.DisconnectAsync(disconnectTimeout.Token); }
                catch (OperationCanceledException) when (disconnectTimeout.IsCancellationRequested) { Console.WriteLine("Mailbox disconnect timed out after 5s."); }
                Console.WriteLine($"Mailbox probe finished in {timer.Elapsed.TotalSeconds:F1}s.");
            }
            return;
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; shutdown.Cancel(); };
        var service = new EmailReceiverService(options);
        if (args.Contains("--once", StringComparer.Ordinal))
        {
            await service.RunOnceAsync(shutdown.Token);
            await SendPendingResultsAsync(options, suppressDisabled: true);
            return;
        }

        while (!shutdown.IsCancellationRequested)
        {
            await service.RunOnceAsync(shutdown.Token);
            await SendPendingResultsAsync(options, suppressDisabled: true);
            await service.WaitForMailboxChangeAsync(shutdown.Token);
        }
    }

    private static async Task<(List<OutputRow> Rows, bool RetryableFailure)> QueryDistributorAsync(
        string choice,
        IReadOnlyList<InputRow> inputRows,
        DistributorRateTracker rateTracker,
        LowestPriceProgress progress)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var distributorClient = DistributorFactory.Create(choice, http, rateTracker);
        using var client = distributorClient.Client;
        var supplierName = distributorClient.Name;
        var mpnCache = new Dictionary<string, SupplierSearchResult>();
        var outputRows = new List<OutputRow>();
        var retryableFailure = false;

        foreach (var row in inputRows)
        {
            var outputRow = new OutputRow { Input = row };
            var (cleanedMpn, alternates) = MpnCleaner.Clean(row.Mpn);
            var remarks = "";

            if (string.IsNullOrWhiteSpace(cleanedMpn))
            {
                remarks = "Skipped: not a real MPN";
            }
            else
            {
                if (retryableFailure)
                {
                    outputRow.Remarks = "Waiting for quota; will continue from pending/";
                    outputRows.Add(outputRow);
                    continue;
                }

                if (!mpnCache.TryGetValue(cleanedMpn, out var result))
                {
                    result = await client.SearchAsync(cleanedMpn);
                    mpnCache[cleanedMpn] = result;
                    await Task.Delay(600);
                }

                if (result.StatusCode is 401 or 403 or 429)
                {
                    retryableFailure = true;
                    remarks = $"Waiting for quota; HTTP {result.StatusCode}";
                }
                else if (result.Response?.Products.Count > 0)
                {
                    var qty = int.TryParse(row.Qty, out var parsedQty) ? parsedQty : 0;
                    var (offer, offerRemarks) = OfferSelector.SelectBest(
                        result.Response.Products, qty, cleanedMpn, row.Mfg, supplierName);
                    outputRow.ChosenOffer = offer;
                    remarks = offer == null ? offerRemarks : offerRemarks;
                }
                else
                {
                    remarks = result.StatusCode is 200 or 404 ? "Not found" : $"HTTP {result.StatusCode}";
                }
            }

            if (!string.IsNullOrEmpty(alternates))
                remarks = (remarks + "; Alternates: " + alternates).TrimStart(';', ' ');
            outputRow.Remarks = remarks;
            outputRows.Add(outputRow);
        }

        progress.Finished(supplierName, outputRows.Count);
        return (outputRows, retryableFailure);
    }
}
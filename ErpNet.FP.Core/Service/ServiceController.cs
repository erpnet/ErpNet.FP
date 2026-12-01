namespace ErpNet.FP.Core.Service
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using ErpNet.FP.Core.Configuration;
    using ErpNet.FP.Core.Transports;
    using Serilog;

    public interface IServiceController
    {
        Dictionary<string, DeviceInfo> PrintersInfo { get; }

        Dictionary<string, IFiscalPrinter> Printers { get; }

        Dictionary<string, PrinterConfig> ConfiguredPrinters { get; }

        Dictionary<string, PrinterProperties> PrintersProperties { get; set; }

        Task<object?> RunAsync(PrintJob printJob);

        TaskInfoResult GetTaskInfo(string taskId);

        bool Detect(bool forceAutoDetect = false);

        bool IsReady { get; }

        string ServerId { get; }

        bool AutoDetect { get; set; }

        int UdpBeaconPort { get; set; }

        WebAccessOptions WebAccess { get; set; }

        string ExcludePortList { get; set; }

        int DetectionTimeout { get; set; }

        bool ConfigurePrinter(PrinterConfigWithId printerConfigWithId);
        bool UpdateConfiguredPrinter(string existingId, PrinterConfigWithId printerConfigWithId);

        bool DeletePrinter(PrinterConfigWithId printerConfigWithId);
    }

    public abstract class ServiceControllerContext : IServiceController
    {

        private Task? consumer;
        private readonly object taskSyncLock = new object();
        private readonly object consumerSyncLock = new object();
        private readonly ConcurrentQueue<Action> channelRetirementQueue = new ConcurrentQueue<Action>();
        protected volatile bool isReady = false;

        protected ServiceOptions configOptions = new ServiceOptions();
        public string ServerId { get; private set; } = string.Empty;
        public Provider.Provider Provider { get; protected set; }
        public Dictionary<string, DeviceInfo> PrintersInfo { get; } = new Dictionary<string, DeviceInfo>();
        public Dictionary<string, IFiscalPrinter> Printers { get; } = new Dictionary<string, IFiscalPrinter>();
        public Dictionary<string, PrinterConfig> ConfiguredPrinters
        {
            get => configOptions.Printers;
        }

        public Dictionary<string, PrinterProperties> PrintersProperties
        {
            get => configOptions.PrintersProperties;
            set
            {
                configOptions.PrintersProperties = value;
                WriteOptions();
            }
        }
        public ConcurrentQueue<string> TaskQueue { get; } = new ConcurrentQueue<string>();
        public ConcurrentDictionary<string, PrintJob> Tasks { get; } = new ConcurrentDictionary<string, PrintJob>();
        public bool IsReady { get => isReady; set => isReady = value; }

        public bool AutoDetect
        {
            get => configOptions.AutoDetect;

            set
            {
                configOptions.AutoDetect = value;
                WriteOptions();
            }
        }

        public int UdpBeaconPort
        {
            get => configOptions.UdpBeaconPort;

            set
            {
                configOptions.UdpBeaconPort = value;
                WriteOptions();
            }
        }

        public string ExcludePortList
        {
            get => configOptions.ExcludePortList;
            set
            {
                configOptions.ExcludePortList = value;
                WriteOptions();
            }
        }

        public int DetectionTimeout
        {
            get => configOptions.DetectionTimeout;
            set
            {
                configOptions.DetectionTimeout = value;
                WriteOptions();
            }
        }

        public WebAccessOptions WebAccess
        {
            get => configOptions.WebAccess;
            set
            {
                configOptions.WebAccess = value;
                WriteOptions();
            }
        }

        public ServiceControllerContext()
        {
            Provider = new Provider.Provider(configOptions);
        }

        protected abstract void SetupProvider();
        protected abstract void WriteOptions();

        protected virtual void Setup()
        {
            ReadOptions();
            SetupProvider();
            isReady = true;
            Task.Run(() => Detect());
        }

        protected virtual void ReadOptions()
        {
            // Server ID
            if (String.IsNullOrEmpty(configOptions.ServerId))
            {
                // serverId is RFC7515 Guid
                var serverId = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
                    .Substring(0, 22)
                    .Replace("/", "_")
                    .Replace("+", "-");
                configOptions.ServerId = serverId;
            }
            this.ServerId = configOptions.ServerId;
        }

        public bool Detect(bool forceAutoDetect = false)
        {
            lock (taskSyncLock)
            {
                if (TaskQueue.Count == 0 && isReady)
                {
                    isReady = false;

                    try
                    {

                        PrintersInfo.Clear();
                        Printers.Clear();

                        // Detecting configured printers
                        if (configOptions.Printers != null && configOptions.Printers.Count != 0)
                        {
                            Log.Information("Detecting configured printers...");
                            foreach (var printerSetting in configOptions.Printers)
                            {
                                var uriForLog = global::ErpNet.FP.Core.Provider.Provider.RedactDeviceUri(printerSetting.Value.Uri);
                                string logString = uriForLog == null
                                    ? $"Trying {printerSetting.Key}: device URI (address omitted)"
                                    : $"Trying {printerSetting.Key}: {uriForLog}";
                                var uri = printerSetting.Value.Uri;
                                if (uri.Length > 0)
                                {
                                    try
                                    {
                                        var printer = Provider.Connect(printerSetting.Value.Uri, configOptions, false, null);
                                        Log.Information($"{logString}, OK");
                                        PrintersInfo.Add(printerSetting.Key, printer.DeviceInfo);
                                        Printers.Add(printerSetting.Key, printer);
                                    }
                                    catch (Exception ex)
                                    {
                                        var failure = global::ErpNet.FP.Core.Provider.Provider.DescribeDeviceError(printerSetting.Value.Uri, ex);
                                        Log.Information($"{logString}, failed: {failure}");
                                        // Do not add this printer, it fails to connect.
                                    }
                                }
                            }

                            /*
                            // Auto cache to config all listed printers, for future use
                            // It is possible to have aliases, i.e. different PrinterId with the same Uri
                            foreach (var printer in Printers)
                            {
                                configOptions.Printers[printer.Key] = new PrinterConfig { Uri = printer.Value.DeviceInfo.Uri };
                            }
                            */
                        }
                        
                        var excludePortList = configOptions.ExcludePortList
                            .Split(new char[] { ',', ';', ':', ' ', '|' }, StringSplitOptions.RemoveEmptyEntries)
                            .ToList();
                        foreach (var printer in Printers)
                        {
                            // use Uris instead of Channels
                            var usedChannel = printer.Value.DeviceInfo.Uri.Split("//")[1].Split(':')[0];
                            if (!excludePortList.Contains(usedChannel) && usedChannel.StartsWith("COM"))
                                excludePortList.Add(usedChannel);
                        }
                        // Autodetecting
                        var autoDetectedPrinters = new Dictionary<string, PrinterConfig>();
                        if (forceAutoDetect || configOptions.AutoDetect)
                        {
                            Log.Information("Autodetecting local printers...");
                            var printers = Provider.DetectAvailablePrinters(excludePortList);
                            foreach (KeyValuePair<string, IFiscalPrinter> printer in printers)
                            {
                                AddPrinter(printer.Value);
                            }
                        }

                        // configOptions.AutoDetect = Printers.Count == 0;

                        WriteOptions();

                        Log.Information($"Detecting done. Found {Printers.Count} available printer(s).");

                    }
                    finally
                    {
                        isReady = true;
                    }

                    return true;
                }
                return false;
            }
        }

        public TaskInfoResult GetTaskInfo(string taskId)
        {
            lock (taskSyncLock)
            {
                var taskInfoResult = new TaskInfoResult();
                {
                    if (Tasks.TryGetValue(taskId, out var printJob)
                        && printJob is not null)
                    {
                        taskInfoResult.TaskStatus = printJob.TaskStatus;
                        if (printJob.Result != null)
                        {
                            taskInfoResult.Result = printJob.Result;
                        }
                    }
                }
                return taskInfoResult;
            }
        }

        public async Task<object?> RunAsync(PrintJob printJob)
        {
            try
            {
                var taskId = Enqueue(printJob);

                if (printJob.AsyncTimeout == 0)
                {
                    return new TaskIdResult { TaskId = taskId };
                }
                return await Task.Run(() => RunTask(taskId, printJob.AsyncTimeout));
            }
            catch (StandardizedStatusMessageException e)
            {
                var status = new DeviceStatus();
                status.AddError(e.Code, e.Message);
                return status;
            }
        }

        public object? RunTask(string taskId, int asyncTimeout)
        {
            const int timeoutMinimalStep = 50; // check the queue every 50 ms
            if (asyncTimeout < 0) asyncTimeout = PrintJob.DefaultTimeout;
            if (Tasks.TryGetValue(taskId, out var printJob)
                && printJob is not null)
            {
                // While the print job is not finished
                while (printJob.Finished == null)
                {
                    // We give the device some time to process the job
                    Thread.Sleep(timeoutMinimalStep);
                    asyncTimeout -= timeoutMinimalStep;
                    if (asyncTimeout <= 0) // Async timeout occured, so return taskId
                    {
                        return new TaskIdResult { TaskId = taskId };
                    }
                }
                return printJob.Result;
            }
            else
            {
                return null;
            }
        }

        private void EnsureConsumer()
        {
            lock (consumerSyncLock)
            {
                if (consumer == null || consumer.IsCompleted || consumer.IsFaulted)
                {
                    consumer = Task.Factory.StartNew(() => ConsumeTaskQueue(), TaskCreationOptions.LongRunning);
                }
            }
        }

        public void ConsumeTaskQueue()
        {
            // Print jobs first; deferred channel retirements run after the already queued jobs.
            while (true)
            {
                if (TaskQueue.TryDequeue(out var taskId))
                {
                    if (string.IsNullOrEmpty(taskId))
                    {
                        continue;
                    }

                    if (Tasks.TryGetValue(taskId, out var printJob))
                    {
                        printJob?.Run();
                    }
                    continue;
                }

                if (channelRetirementQueue.TryDequeue(out var retireChannel))
                {
                    retireChannel();
                    continue;
                }

                break;
            }
        }

        public string Enqueue(PrintJob printJob)
        {
            // CASE: Clearing Expired Tasks
            // ClearExpiredTasks();

            // taskId is RFC7515 Guid
            var taskId = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
                .Substring(0, 22)
                .Replace("/", "_")
                .Replace("+", "-");

            if (!string.IsNullOrEmpty(printJob.TaskId))
            {
                // override generated taskId with user supplied taskId
                taskId = printJob.TaskId;

                // maximum length of 60 characters validation
                if (taskId.Length > 60)
                {
                    throw new StandardizedStatusMessageException($"Task Id is too long", "E110");
                }

                // printable characters validation
                var nonPrintableCharactersPattern = @"[\x01-\x1F]";
                Match match = Regex.Match(taskId, nonPrintableCharactersPattern, RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    throw new StandardizedStatusMessageException($"Use only printable charaters for Task Id", "E110");
                }
            }

            if (Tasks.ContainsKey(taskId))
            {
                throw new StandardizedStatusMessageException($"Task Id \"{taskId}\" is already used", "E109");
            }

            Tasks[taskId] = printJob;
            TaskQueue.Enqueue(taskId);

            // Ensure that there is a running ConsumerThread, that will process the queue
            EnsureConsumer();

            return taskId;
        }

        public void AddPrinter(IFiscalPrinter printer)
        {
            // We use serial number of local connected fiscal printers as Printer ID
            var baseID = printer.DeviceInfo.SerialNumber.ToLowerInvariant();

            var printerID = baseID;
            int duplicateNumber = 0;
            while (PrintersInfo.ContainsKey(printerID))
            {
                if (PrintersInfo[printerID].Uri == printer.DeviceInfo.Uri)
                {
                    // Do not add enumeration for duplicated Id and Uri
                    return;
                }
                duplicateNumber++;
                printerID = $"{baseID}_{duplicateNumber}";
            }
            PrintersInfo.Add(printerID, printer.DeviceInfo);
            Printers.Add(printerID, printer);
            Log.Information($"Found {printerID}: {printer.DeviceInfo.Uri}");
        }

        private static bool IsValidDeviceUri(string deviceUri)
        {
            var schemeSeparator = deviceUri.IndexOf("://", StringComparison.Ordinal);
            if (schemeSeparator < 0)
            {
                return false;
            }

            if (!TcpDeviceUri.IsTcpScheme(deviceUri.Substring(0, schemeSeparator)))
            {
                // Other transports validate their own address format.
                return true;
            }

            return TcpDeviceUri.TryParse(deviceUri, out _, out _, out _, out _, out _, out _);
        }

        private void ScheduleChannelRetirement(string deviceUri)
        {
            channelRetirementQueue.Enqueue(() => Provider.InvalidateChannel(deviceUri));
            EnsureConsumer();
        }
        public bool ConfigurePrinter(PrinterConfigWithId printerConfigWithId)
        {
            if (String.IsNullOrEmpty(printerConfigWithId.Id)
                || String.IsNullOrEmpty(printerConfigWithId.Uri)
                || global::ErpNet.FP.Core.Provider.Provider.IsMaskedDeviceUri(printerConfigWithId.Uri)
                || !IsValidDeviceUri(printerConfigWithId.Uri))
            {
                return false;
            }
            lock (taskSyncLock)
            {
                ConfiguredPrinters.Add(printerConfigWithId.Id, printerConfigWithId);
                WriteOptions();
                return true;
            }
        }

        public bool UpdateConfiguredPrinter(string existingId, PrinterConfigWithId printerConfigWithId)
        {
            if (String.IsNullOrEmpty(existingId)
                || String.IsNullOrEmpty(printerConfigWithId.Id)
                || String.IsNullOrEmpty(printerConfigWithId.Uri)
                || !IsValidDeviceUri(printerConfigWithId.Uri))
            {
                return false;
            }

            lock (taskSyncLock)
            {
                if (!ConfiguredPrinters.TryGetValue(existingId, out var existingConfig)
                    || (existingId != printerConfigWithId.Id && ConfiguredPrinters.ContainsKey(printerConfigWithId.Id))
                    || !global::ErpNet.FP.Core.Provider.Provider.TryRestoreDeviceUriSecret(
                        existingConfig.Uri,
                        printerConfigWithId.Uri,
                        out var uriToStore))
                {
                    return false;
                }

                var previousUri = existingConfig.Uri;
                var updatedConfig = new PrinterConfig { Uri = uriToStore };
                if (existingId == printerConfigWithId.Id)
                {
                    ConfiguredPrinters[existingId] = updatedConfig;
                }
                else
                {
                    ConfiguredPrinters.Remove(existingId);
                    ConfiguredPrinters.Add(printerConfigWithId.Id, updatedConfig);
                }

                WriteOptions();
                var otherPrinterUris = ConfiguredPrinters
                    .Where(config => !string.Equals(config.Key, printerConfigWithId.Id, StringComparison.Ordinal))
                    .Select(config => config.Value.Uri)
                    .ToList();
                var connectionSharedWithOthers = otherPrinterUris
                    .Any(uri => TcpDeviceUri.HasSameConnection(uri, previousUri));
                if (TcpDeviceUri.NeedsChannelRetirement(previousUri, uriToStore, otherPrinterUris))
                {
                    ScheduleChannelRetirement(previousUri);
                }
                else if (!connectionSharedWithOthers
                    && !TcpDeviceUri.HasSameSecret(previousUri, uriToStore))
                {
                    // The connection stays the same but the password changed: close the channel
                    // now, so the device releases the session before the next detection.
                    Provider.InvalidateChannel(previousUri);
                }
                return true;
            }
        }

        public bool DeletePrinter(PrinterConfigWithId printerConfigWithId)
        {
            if (String.IsNullOrEmpty(printerConfigWithId.Id))
            {
                return false;
            }
            lock (taskSyncLock)
            {
                if (!ConfiguredPrinters.TryGetValue(printerConfigWithId.Id, out var deletedConfig)
                    || !ConfiguredPrinters.Remove(printerConfigWithId.Id))
                {
                    return false;
                }
                WriteOptions();
                if (!ConfiguredPrinters.Values.Any(config =>
                    global::ErpNet.FP.Core.Provider.Provider.HasSameDeviceConnection(config.Uri, deletedConfig.Uri)))
                {
                    ScheduleChannelRetirement(deletedConfig.Uri);
                }
                return true;
            }
        }
    }
}

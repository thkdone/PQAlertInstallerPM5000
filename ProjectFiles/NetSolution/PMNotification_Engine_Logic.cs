#region Using directives
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Xml.Serialization;
using FTOptix.HMIProject;
using FTOptix.NetLogic;
using UAManagedCore;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.ImageSharp;
using OxyPlot.Series;
using FTOptix.Core;
using System.IO;
using System.Text;
using OxyPlot.Legends;
using System.Threading;
using System.Data;
using FTOptix.RAEtherNetIP;
using FTOptix.WebUI;
using FTOptix.SerialPort;
#endregion

public class PMNotification_Engine_Logic : BaseNetLogic
{
    //Fields
    private IUAVariable statusString;
    private IUAVariable emailServiceTest; //0 - not initated, 1 - ok, 2 - error
    private IUANode devicesFolder;
    private IUANode usersFolder;
    private const int MaxEventCountPerDevice = 100;
    private PeriodicTask mainPeriodicTask;
    private string tempPath;
    private Boolean taskIsLocked;
    private int taskOverlap = 0;
    #region Lifecycle
    public override void Start()
    {
        devicesFolder = InformationModel.Get(LogicObject.GetVariable("devicesFolder").Value);
        usersFolder = InformationModel.Get(LogicObject.GetVariable("usersFolder").Value);
        statusString = LogicObject.GetVariable("statusString");
        AddDevicesToUsers();
        emailServiceTest = InformationModel.Get(LogicObject.GetVariable("generalSettings").Value).GetVariable("status");
        emailServiceTest.Value = 0;
        tempPath = new ResourceUri(LogicObject.Get<IUAVariable>("pathWaveform").Value).Uri;

        int logReadFrequency = InformationModel.Get(LogicObject.GetVariable("generalSettings").Value).GetVariable("LogReadFrequency").Value;
        if(logReadFrequency < 3 || logReadFrequency > 21600)
            Log.Info("DeviceNotifications", $"LogReadFrequency value: {logReadFrequency} is out of range (3s–6h). Clamping applied.");

        logReadFrequency = 1000 * Math.Max(3, Math.Min(21600, logReadFrequency));
        mainPeriodicTask = new PeriodicTask(FetchEventsFromDevicesAsync, logReadFrequency, LogicObject);
        mainPeriodicTask.Start();
    }
    public override void Stop()
    {
        mainPeriodicTask.Dispose();
    }
    #endregion
    #region Device Event Fetching
    private async void FetchEventsFromDevicesAsync()
    {
        if(!taskIsLocked) taskIsLocked = true;
        else
        {
            taskOverlap += 1;
            Log.Info("DeviceNotification", "Main task overlaps " + taskOverlap + " times.");
            return;

        }
        taskOverlap = 0;
        taskIsLocked = true;
        var stopwatch = Stopwatch.StartNew();
        await FetchEventsFromPowerMonitorAsync();

        await FetchEventsFromISenseAsync();

        if(emailServiceTest.Value != 1) CheckEmailService();
        if(emailServiceTest.Value == 1) SendNotificationsAsync();
        stopwatch.Stop();

        LogicObject.GetVariable("loopTime").Value = stopwatch.ElapsedMilliseconds;
        UpdateLoopStatus("end", stopwatch.ElapsedMilliseconds);
        taskIsLocked = false;
    }
    private async Task FetchEventsFromPowerMonitorAsync()
    {

        foreach(var device in devicesFolder.GetNodesByType<PQAlert_PowerMonitor>().ToList())
        {
            UpdateLoopStatus("Getting events list... ", 0, device.nameToDisplay);

            bool connectionReestablished = device.DeviceStatus.connectionStatus as int? == 0;
            if(!IsHttpEnabled(device)) continue;

            string deviceIpAddress = device.GetVariable("httpEnable/ipAddress").Value;
            int devicePort = device.GetVariable("httpEnable/port").Value;
            string filePath = $"http://{deviceIpAddress}:{devicePort}/LoggingResults/Power_Quality_Log.csv";

            int connectionTimeout = device.GetVariable("httpEnable/connectionTimeout").Value;

            var stopwatch = Stopwatch.StartNew();

            try
            {
                string csvData = string.Empty;
                using(var httpClient = CreateHttpClient("", "", connectionTimeout))

                {
                    var response = await httpClient.GetAsync(filePath);

                    if(response.IsSuccessStatusCode)
                    {
                        csvData = await response.Content.ReadAsStringAsync();
                    }
                    else
                    {
                        stopwatch.Stop();
                        UpdateDeviceErrorStatus(device, $"HTTP error {(int)response.StatusCode} - {response.ReasonPhrase}", stopwatch.ElapsedMilliseconds);
                        continue;
                    }
                }

                stopwatch.Stop();
                UpdateDeviceSuccessStatus(device, stopwatch.ElapsedMilliseconds);

                if(string.IsNullOrWhiteSpace(csvData)) continue;

                var eventRecords = new List<string>(csvData.Split('\n'));
                if(eventRecords.Count == 0) continue;

                var lastSavedEvent = GetLastSavedEvent(device);
                var eventsToAdd = new List<PowerEvent>();

                foreach(var eventRecord in eventRecords.AsEnumerable().Reverse())
                {

                    if(TryParsePowerMonitorEventCsv(eventRecord, out PowerEvent powerEvent))
                    {
                        if(IsDuplicateEvent(powerEvent, lastSavedEvent)) break;
                        eventsToAdd.Add(powerEvent);
                    }
                    else
                    {
                        if(eventRecord != "" || eventRecord == eventRecords.First()) // two known problems.
                            Log.Info("DeviceNotifications", $"Device: {device.nameToDisplay}. Failed to parse CSV row: {eventRecord}");
                    }
                }

                foreach(var eventToAdd in eventsToAdd.AsEnumerable().Reverse())
                {
                    UpdateLoopStatus("Adding events to FT Optix... ", 0, device.nameToDisplay, eventToAdd.Event_Type);
                    AddDeviceEvent(device, eventToAdd, connectionReestablished);
                }
            }
            catch(Exception ex)
            {
                stopwatch.Stop();
                UpdateDeviceErrorStatus(device, ex.Message, stopwatch.ElapsedMilliseconds);
                continue;
            }
        }
    }
    private async Task FetchEventsFromISenseAsync()
    {
        foreach(var device in devicesFolder.GetNodesByType<PQAlert_iSense>().ToList())
        {
            UpdateLoopStatus("Getting events list... ", 0, device.nameToDisplay);
            bool connectionReestablished = device.DeviceStatus.connectionStatus as int? == 0 || !device.DeviceStatus.wasScannedBefore;
            if(!IsHttpEnabled(device)) continue;

            string deviceIpAddress = device.GetVariable("httpEnable/ipAddress").Value;
            int devicePort = device.GetVariable("httpEnable/port").Value;
            string filePath = $"http://{deviceIpAddress}:{devicePort}/user/eventSummaryList.xml";
            string snFilePath = $"http://{deviceIpAddress}:{devicePort}/user/livestatus.shtm";
            string eventFilePath = $"http://{deviceIpAddress}:{devicePort}/user/eventdetail.shtm?eventId=";
            int connectionTimeout = device.GetVariable("httpEnable/connectionTimeout").Value;
            string user = device.GetVariable("Credentials/user").Value;
            string password = device.GetVariable("Credentials/password").Value;

            var stopwatch = Stopwatch.StartNew();

            try
            {
                EventSummaries_iSenseInternal eventSummaries;
                var eventsToAdd = new List<PowerEvent>();
                bool stopEarly = false;
                using(var httpClient = CreateHttpClient(user, password, connectionTimeout))

                {
                    var responseXML = await httpClient.GetAsync(filePath);

                    if(responseXML.IsSuccessStatusCode)
                    {
                        using var stream = await responseXML.Content.ReadAsStreamAsync();
                        var serializer = new XmlSerializer(typeof(EventSummaries_iSenseInternal));
                        eventSummaries = (EventSummaries_iSenseInternal)serializer.Deserialize(stream); ;
                    }
                    else
                    {
                        stopwatch.Stop();
                        UpdateDeviceErrorStatus(device, $"HTTP error {(int)responseXML.StatusCode} - {responseXML.ReasonPhrase}", stopwatch.ElapsedMilliseconds);
                        continue;
                    }


                    if(eventSummaries?.Summaries == null || eventSummaries.Summaries.Count == 0)
                    {
                        device.DeviceStatus.wasScannedBefore = true;
                        stopwatch.Stop();
                        UpdateDeviceSuccessStatus(device, stopwatch.ElapsedMilliseconds);
                        continue;
                    } 
       
                    var lastSavedEvent = GetLastSavedEvent(device);
                    bool isFirstEventHandled = false;
                    bool hasDeviceDetails = false;
                    int numberOfIteration = 0;
                    int maxNumberOfIteration = 5;
                
                    foreach(var eventRecord in eventSummaries.Summaries.Where(e => e.StartTime != DateTimeOffset.FromUnixTimeSeconds(0)).Take(MaxEventCountPerDevice))
                    {
                        string status = "";

                        if(!TryParseISenseEventXml(eventRecord, out PowerEvent powerEvent))
                        {
                            Log.Info("DeviceNotifications", $"Device: {device.nameToDisplay}. Failed to parse XML row.");
                            continue;
                        }

                        if(IsDuplicateEvent(powerEvent, lastSavedEvent))
                            break;

                        bool shouldFetchDetails = true;

                        if(!isFirstEventHandled && !device.DeviceStatus.wasScannedBefore)
                        {
                            (hasDeviceDetails, status) = await FetchISenseEventDetailsAsync(httpClient, powerEvent, eventFilePath, deviceIpAddress);
                            isFirstEventHandled = true;
                        }
                        else if(!device.DeviceStatus.wasScannedBefore)
                        {
                            hasDeviceDetails = true;
                            shouldFetchDetails = false;
                        }

                        if(shouldFetchDetails && device.DeviceStatus.wasScannedBefore)
                        {
                            (hasDeviceDetails, status) = await FetchISenseEventDetailsAsync(httpClient, powerEvent, eventFilePath, deviceIpAddress);
                            numberOfIteration++;

                            if(numberOfIteration == maxNumberOfIteration)
                            {
                                Thread.Sleep(1000);
                                numberOfIteration = 0;
                            }
                        }

                        if(hasDeviceDetails)
                        {
                            UpdateLoopStatus("Adding event details... ", 0, device.nameToDisplay, $"{powerEvent.Event_Type}_{powerEvent.RecordIdentifier}");
                            eventsToAdd.Add(powerEvent);
                        }
                        else
                        {
                            stopEarly = true;
                            UpdateDeviceErrorStatus(device, status, stopwatch.ElapsedMilliseconds);
                            stopwatch.Stop();
                            Log.Info("DeviceNotifications", $"Device: {device.nameToDisplay}. Failed to get event details.");
                            break;
                        }
                    }
                }

                if(!stopEarly)
                {
                    stopwatch.Stop();
                    UpdateDeviceSuccessStatus(device, stopwatch.ElapsedMilliseconds);
                }

                if(!device.DeviceStatus.wasScannedBefore) device.DeviceStatus.wasScannedBefore = true;

                foreach(var eventToAdd in eventsToAdd.AsEnumerable().Reverse())
                {
                    UpdateLoopStatus("Adding events to FT Optix... ", 0, device.nameToDisplay, eventToAdd.Event_Type + "_" + eventToAdd.RecordIdentifier);
                    AddDeviceEvent(device, eventToAdd, connectionReestablished);
                }

                if(eventsToAdd.Count > 0)
                {
                    float.TryParse(eventsToAdd[0].iSenseDetails.NominalRMSVoltage, out var nominalVolatageFloat);
                    device.NominalVoltage = nominalVolatageFloat;
                }
            }
            catch(Exception ex)
            {
                stopwatch.Stop();
                UpdateDeviceErrorStatus(device, ex.Message, stopwatch.ElapsedMilliseconds);
                continue;
            }
        }
    }
    private async Task<(bool, string)> FetchISenseEventDetailsAsync(HttpClient httpClient, PowerEvent powerEvent, string filePath, string deviceIPAddress)
    {
        string status;

        try
        {
            string eventDetailUrl = filePath + powerEvent.RecordIdentifier;
            async Task<(string, string)> GetHtmlAsync(string url)
            {
                var response = await httpClient.GetAsync(url);
                if(!response.IsSuccessStatusCode)
                    return (null, $@"FetchISenseEventDetailsAsync | {response.StatusCode}: {response.ReasonPhrase}");
                return (await response.Content.ReadAsStringAsync(), "");
            }
            (string html,status) = await GetHtmlAsync(eventDetailUrl);
            if(html == null) return (false, status);

            string ExtractString(string pattern)
            {
                var match = Regex.Match(html, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
                return match.Success && match.Groups.Count > 1
                    ? match.Groups[1].Value.Trim('"')
                    : "";
            }

            string ExtractScriptBlock()
            {
                var match = Regex.Match(html, @"<script[^>]*>\s*(var\s+serialNumber.+?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                return match.Success && match.Groups.Count > 1
                    ? match.Groups[1].Value
                    : "";
            }

            var nominalRmsVoltage = ExtractString(@"var\s+nominalRMSVoltage\s*=\s*(\d+)");

            if(string.IsNullOrEmpty(nominalRmsVoltage))
            {
                (var isUnlocked, status) = await TurnOnISenseLogsAsync(deviceIPAddress);
                if(!isUnlocked) return (false, status);

                (html, status) = await GetHtmlAsync(eventDetailUrl);
                if(html == null) return (false, status);

                nominalRmsVoltage = ExtractString(@"var\s+nominalRMSVoltage\s*=\s*(\d+)");

                if (string.IsNullOrEmpty(nominalRmsVoltage)) return (false, $@"FetchISenseEventDetailsAsync | Event details page loaded, but no data was found.");
            }


            var details = new iSenseDetails
            {
                NominalRMSVoltage = ExtractString(@"var\s+nominalRMSVoltage\s*=\s*(\d+)"),
                scriptBlock = ExtractScriptBlock()
            };

            powerEvent.iSenseDetails = details;

            return (true, "");
        }
        catch(Exception ex)
        {
            return (false, $@"FetchISenseEventDetailsAsync | {ex.Message}");
        }
    }
    #endregion
    #region Event Parsing
    private bool TryParsePowerMonitorEventCsv(string csvLine, out PowerEvent powerEvent)
    {
        powerEvent = null;

        if(string.IsNullOrWhiteSpace(csvLine)) return false;

        var eventRecordSplited = csvLine.Split(',');
        if(eventRecordSplited.Length < 22) return false;
        if(!int.TryParse(eventRecordSplited[0], out _)) return false;

        try
        {
            powerEvent = new PowerEvent
            {
                RecordIdentifier = int.Parse(eventRecordSplited[0]),
                Event_Type = eventRecordSplited[1].Replace(" ", "_"),
                Sub_Event_Code = int.Parse(eventRecordSplited[2]),
                Local_Timestamp = PowerEvent.ParseTimestamp(
                    int.Parse(eventRecordSplited[3]), int.Parse(eventRecordSplited[4]),
                    int.Parse(eventRecordSplited[5]), int.Parse(eventRecordSplited[6]), int.Parse(eventRecordSplited[7])),
                UTC_Timestamp = PowerEvent.ParseTimestamp(
                    int.Parse(eventRecordSplited[8]), int.Parse(eventRecordSplited[9]),
                    int.Parse(eventRecordSplited[10]), int.Parse(eventRecordSplited[11]), int.Parse(eventRecordSplited[12])),
                Association_Timestamp = PowerEvent.ParseTimestamp(
                    int.Parse(eventRecordSplited[13]), int.Parse(eventRecordSplited[14]),
                    int.Parse(eventRecordSplited[15]), int.Parse(eventRecordSplited[16]), int.Parse(eventRecordSplited[17])),
                Event_Duration = eventRecordSplited[18],
                Min_or_Max = float.Parse(eventRecordSplited[19].Replace("%", "")),
                Trip_Point = float.Parse(eventRecordSplited[20].Replace("%", "")),
                WSB_Originator = int.Parse(eventRecordSplited[21])
            };

            return true;
        }
        catch
        {
            return false;
        }
    }
    private bool TryParseISenseEventXml(EventSummary_iSenseInternal summary, out PowerEvent powerEvent)
    {
        powerEvent = null;

        try
        {
            powerEvent = new PowerEvent
            {
                RecordIdentifier = summary.EventId,
                Local_Timestamp = summary.StartTime.DateTime,
                UTC_Timestamp = summary.StartTime.UtcDateTime,
                WorstRMS = summary.WorstCaseRmsPct,
                Event_Type = summary.Type,
                Event_Duration = summary.Duration
            };

            return true;
        }
        catch
        {
            return false;
        }
    }
    private bool IsDuplicateEvent(PowerEvent newEvent, PMNotification_eventObject lastSaved)
    {
        if(lastSaved == null) return false;

        return lastSaved.UTC_Timestamp == newEvent.UTC_Timestamp &&
               lastSaved.Event_Type == newEvent.Event_Type;
    }
    #endregion
    #region Device Event Management
    private void AddDeviceEvent(PMNotification_Device device, PowerEvent deviceEventInternal, bool connectionReestablished)
    {

        //Create new object
        PMNotification_eventObject newEvent = InformationModel.Make<PMNotification_eventObject>("DeviceEvent_" + deviceEventInternal.Event_Type
            + deviceEventInternal.Sub_Event_Code + deviceEventInternal.UTC_Timestamp.ToString());

        newEvent.Event_Type = deviceEventInternal.Event_Type;
        newEvent.Sub_Event_Code = deviceEventInternal.Sub_Event_Code;
        newEvent.Local_Timestamp = deviceEventInternal.Local_Timestamp;
        newEvent.UTC_Timestamp = deviceEventInternal.UTC_Timestamp;
        newEvent.Association_Timestamp = deviceEventInternal.Association_Timestamp;
        newEvent.Event_Duration = deviceEventInternal.Event_Duration;
        newEvent.Min_or_Max = deviceEventInternal.Min_or_Max;
        newEvent.Trip_Point = deviceEventInternal.Trip_Point;
        newEvent.WSB_Originator = deviceEventInternal.WSB_Originator;
        newEvent.index = deviceEventInternal.RecordIdentifier;
        newEvent.WorstRMS = deviceEventInternal.WorstRMS;
        newEvent.NotificationProcessed = connectionReestablished;

        if(device is PQAlert_iSense && deviceEventInternal.iSenseDetails != null)
        {
            newEvent.iSenseData.NominalRMSVoltage = deviceEventInternal.iSenseDetails.NominalRMSVoltage;
            newEvent.iSenseData.scriptBlock = deviceEventInternal.iSenseDetails.scriptBlock;
        }

        device.PowerQualityEvents.Add(newEvent);
        if(device.PowerQualityEvents.GetNodesByType<PMNotification_eventObject>().Count() > MaxEventCountPerDevice) device.PowerQualityEvents.Remove(device.PowerQualityEvents.GetNodesByType<PMNotification_eventObject>().First());

    }
    private PMNotification_eventObject GetLastSavedEvent(PMNotification_Device device)
    {
        return device.PowerQualityEvents?.Children?.LastOrDefault() as PMNotification_eventObject;
    }
    private void UpdateDeviceSuccessStatus(PMNotification_Device device, long responseTimeMs)
    {
        device.DeviceStatus.connectionStatus = 1;
        device.DeviceStatus.successfulConnTime = DateTime.Now;
        device.DeviceStatus.responseTimeMS = (int)responseTimeMs;
    }
    private void UpdateDeviceErrorStatus(PMNotification_Device device, string error, long responseTimeMs)
    {
        device.DeviceStatus.lastError = "Device server error: " + error;
        device.DeviceStatus.connectionStatus = 2;
        device.DeviceStatus.successfulConnTime = DateTime.Now;
        device.DeviceStatus.responseTimeMS = (int)responseTimeMs;
        device.DeviceStatus.lastErrorTimestamp = DateTime.Now;
    }
    #endregion
    #region Email and Notifications
    private void SendNotificationsAsync()
    {
        foreach(var device in devicesFolder.GetNodesByType<PMNotification_Device>().ToList())
        {
            UpdateLoopStatus("Preparing Notifications...", 0, device.nameToDisplay);
            //No events, no point to going through
            if(!device.PowerQualityEvents.Children.Any()) continue;

            List<PQAlert_User> notificationRecipients = new List<PQAlert_User>();
            List<PMNotification_eventObject> eventsToSend = new List<PMNotification_eventObject>();

            List<PMNotification_eventObject> deviceEvents = device.PowerQualityEvents.GetNodesByType<PMNotification_eventObject>().ToList();

            for(int i = 0; i < deviceEvents.Count; i++)
            {

                eventsToSend.Clear();
                notificationRecipients.Clear();


                PMNotification_eventObject eventObject = deviceEvents[i];

                if(eventObject.NotificationProcessed == true) continue;

                eventsToSend.Add(eventObject);

                if(!device.emailEnable)
                {
                    MarkNotificationsProcessed(eventsToSend);
                    continue;
                }

                while((i < deviceEvents.Count - 1)
                    && eventObject.Event_Type == deviceEvents[i + 1].Event_Type
                    && eventObject.UTC_Timestamp == deviceEvents[i + 1].UTC_Timestamp)
                {
                    eventsToSend.Add(deviceEvents[i + 1]);
                    i++;
                }

                // Find the users to which the notification needs to be sent

                foreach(PQAlert_User user in usersFolder.Children)
                {
                    if(IsUserSubscribedToEvent(user, eventObject.Event_Type, device.BrowseName))
                        notificationRecipients.Add(user);
                }

                if(notificationRecipients.Any())
                {
                    UpdateLoopStatus("Sending mails...", 0, device.nameToDisplay, eventsToSend[0].Event_Type);
                    var status = SendEmail(notificationRecipients, eventsToSend, device);
                    if(device is PQAlert_iSense) ClearFolder(tempPath);
                    if(!status)
                    {
                        emailServiceTest.Value = 2;
                        return;
                    }
                    else MarkNotificationsProcessed(eventsToSend);
                }
                else MarkNotificationsProcessed(eventsToSend);
            }
        }
    }
    private void MarkNotificationsProcessed(List<PMNotification_eventObject> sentEvents)
    {
        foreach(var sentEvent in sentEvents)
        {
            sentEvent.NotificationProcessed = true;
        }
    }
    private void CheckEmailService()
    {
        var emailLogicEngine = InformationModel.GetObject(LogicObject.GetVariable("emailLogic").Value);
        object[] arguments = new object[] { emailLogicEngine.GetVariable("SenderEmailAddress").Value.Value, "Power Monitor Event Notification - SelfTest",
            "This message was sent to test the EmailService. Do not respond.", false, 0, "", 0 };
        emailLogicEngine.ExecuteMethod("SendEmail", arguments, out object[] outputArgs);
        var methodResponse = (string)outputArgs[0];
        emailServiceTest.Value = methodResponse.Contains("Email sent successfully") ? 1 : 2;
    }
    private bool SendEmail(List<PQAlert_User> recipients, List<PMNotification_eventObject> eventsToSend, PMNotification_Device device)
    {
        //prepare the body

        var dataset = GenerateDeviceSpecificDataSet(device, eventsToSend);
        int eventCombinations;
        
        string message = $@"
            <html>
            <head>
                <style>
                    .container {{ background: #f9f9f9; padding: 15px; border-radius: 8px; border: 1px solid #ddd; }}
                    h2 {{ color: #333; }}
                    table {{ width: 100%; border-collapse: collapse; margin-top: 15px; }}
                    th, td {{ border: 1px solid #ddd; padding: 8px; text-align: left; }}
                    th {{ background: #f1f1f1; }}
                    .additional-info {{ margin-top: 20px; padding: 10px; background-color: #eef; border-radius: 5px; }}
                </style>
            </head>
            <body style='background-color: #ffffff; color: #000000; font-family: Barlow, sans-serif; padding: 20px;'>
                <div class='container'>
                    <h2>Power Quality Event Notification</h2>
                    {GenerateDeviceSpecificHtmlLabels(device, eventsToSend, dataset)}
                    {GenerateDeviceSpecificHtmlTables(device, eventsToSend, dataset)}";

        message += $@"
                    </table>

                    <div class='additional-info'>
                        <h3>Additional Information</h3>
                        <p>{device.AdditionalInformationLine1}</p>
                        <p>{device.AdditionalInformationLine2}</p>
                        <p>{device.AdditionalInformationLine3}</p>
                    </div>
                    {GenerateDeviceWaveForms(device, eventsToSend, dataset, out eventCombinations)}
                </div>
            </body>
            </html>";
        //bool addWaves = false, int eventId = 0, string wavesPath = "", int combination = 0)
        try
        {
            foreach(PQAlert_User recipient in recipients)
            {
                var emailLogicEngine = InformationModel.GetObject(LogicObject.GetVariable("emailLogic").Value);

                object[] arguments = new object[] { recipient.email, getEmailSubject(device), message, eventCombinations != 0, 
                eventsToSend[0].index, tempPath, eventCombinations};
                emailLogicEngine.ExecuteMethod("SendEmail", arguments, out object[] outputArgs);

                string statusMessage = (string)outputArgs[0];

                recipient.UserStatus.lastError = statusMessage;
                recipient.UserStatus.successfulConnTime = DateTime.Now;
                recipient.UserStatus.lastErrorTimestamp = DateTime.Now;

                if(!statusMessage.Contains("Email sent successfully")) return false;
            }
        }
        catch(Exception ex)
        {
            Log.Info("DeviceNotifications", "Cannot send an email. " + ex.Message);
            return false;
        }

        return true;
    }
    private string getEmailSubject(PMNotification_Device device)
    {
        if(device is PQAlert_PowerMonitor) return "Power Monitor 5000 Event Notification";
        else if(device is PQAlert_iSense) return "i-Sense Event Notification";
        else return "Event Notification";
    }
    private object GenerateDeviceSpecificDataSet(PMNotification_Device device, List<PMNotification_eventObject> eventsToSend)
    {

        if(device is PQAlert_PowerMonitor)
        {
            return null;
        }
        else if(device is PQAlert_iSense)
        {
            var jsonString = DataParser_iSense.ExtractJson(eventsToSend[0].iSenseData.scriptBlock);
            return DataParser_iSense.ParsePqEventData(jsonString);
        }

        return null;
    }
    private string GenerateDeviceSpecificHtmlTables(PMNotification_Device device, List<PMNotification_eventObject> eventsToSend, object dataset)
    {
        string message;

        if(device is PQAlert_PowerMonitor powerMonitor)
        {
            message = $@"
            <table>
                        <tr>
                            <th>Sub Event Code</th>
                            <th>Duration (ms)</th>
                            <th>Min or Max</th>
                            <th>Trip Point</th>
                            <th>WSB ID</th>
                        </tr>";

            foreach(PMNotification_eventObject eventObject in eventsToSend)
            {
                message += $@"
                        <tr>
                            <td>{eventObject.Sub_Event_Code}</td>
                            <td>{eventObject.Event_Duration}</td>
                            <td>{eventObject.Min_or_Max:F3}</td>
                            <td>{eventObject.Trip_Point:F2}%</td>
                            <td>{eventObject.WSB_Originator}</td>
                        </tr>";
            }

            return message;

        }
        else if(device is PQAlert_iSense iSense)
        {
            PqEventData_iSense pqdata = (PqEventData_iSense)dataset;

            var sb = new StringBuilder();

            // Start table
            sb.AppendLine("<table>");
            sb.AppendLine("<tr><th>Channel</th>");

            // Dynamically add channel headers (1 to N)
            for(int i = 0; i < pqdata.MinRMSByChannel.Count; i++)
            {
                sb.AppendLine($"<th>{i + 1}</th>");
            }
            sb.AppendLine("</tr>");

            // Min VRMS row
            sb.AppendLine("<tr><td>Min (VRMS)</td>");
            foreach(var value in pqdata.MinRMSByChannel)
            {
                sb.AppendLine($"<td>{value:0.0}</td>");
            }
            sb.AppendLine("</tr>");

            // Max VRMS row
            sb.AppendLine("<tr><td>Max (VRMS)</td>");
            foreach(var value in pqdata.MaxRMSByChannel)
            {
                sb.AppendLine($"<td>{value:0.0}</td>");
            }
            sb.AppendLine("</tr>");

            // Worst Case RMS row
            sb.AppendLine("<tr><td>Worst Case RMS <br> as % of Nominal</td>");
            foreach(var value in pqdata.WcRMSByChannel)
            {
                sb.AppendLine($"<td>{value:0.0}%</td>");
            }
            sb.AppendLine("</tr>");

            // End table
            sb.AppendLine("</table>");

            // Use sb.ToString() to get the final HTML string
            return sb.ToString();
        }
        else
        {
            return "";
        }
    }
    private string GenerateDeviceSpecificHtmlLabels(PMNotification_Device device, List<PMNotification_eventObject> eventsToSend, object dataset)
    {
        if(device is PQAlert_PowerMonitor powerMonitor)
        {
            return $@"
                    <p><b>Device Name:</b> {device.nameToDisplay}</p>
                    <p><b>Device Type:</b> {DeviceTypeTranslator.GetLabel((int)device.GetVariable("DeviceStatus/deviceType").Value.Value)}</p>
                    <p><b>IP Address:</b> {device.GetVariable("httpEnable/ipAddress").Value.Value}</p>
                    <hr>
                    <p><b>Event Type:</b> {eventsToSend[0].Event_Type}</p>
                    <p><b>Start Time (Local):</b> {eventsToSend[0].Local_Timestamp.ToString()}</p>
                    <p><b>Nominal Voltage:</b> {device.NominalVoltage} V</p>
                    <hr>";


        }
        else if(device is PQAlert_iSense iSense)
        {

            PqEventData_iSense pqdata = (PqEventData_iSense)dataset;

            return $@"
                    <p><b>Device Name:</b> {device.nameToDisplay}</p>
                    <p><b>Device Type:</b> {DeviceTypeTranslator.GetLabel((int)device.GetVariable("DeviceStatus/deviceType").Value.Value)}</p>
                    <p><b>IP Address:</b> {device.GetVariable("httpEnable/ipAddress").Value.Value}</p>
                    <p><b>Serial Number:</b> {pqdata.SerialNumber}</p>
                    <hr>
                    <p><b>Event ID:</b> {pqdata.EventId}</p>
                    <p><b>Event Type:</b> {pqdata.EventType}</p>
                    <p><b>Start time:</b> {pqdata.StartTime}</p>
                    <p><b>Worst-Case RMS:</b> {pqdata.MinRMSByChannel.Min().ToString()}V ({(pqdata.MinRMSByChannel.Min() / pqdata.NominalRMSVoltage * 100):0.0}%)</p>
                    <p><b>Nominal Voltage:</b> {pqdata.NominalRMSVoltage:0.00} V</p>
                    <p><b>Duration:</b> {pqdata.FormattedEventDuration} ({(pqdata.EventDurationMicros / (1000000 / pqdata.Frequency)):0.00} cycles)</p>
                    <p><b>Frequency:</b> {pqdata.Frequency:0.0} Hz</p>
                    <hr>";
        }
        else
        {
            return "";
        }
    }
    private string GenerateDeviceWaveForms(PMNotification_Device device, List<PMNotification_eventObject> eventsToSend, object eventDataset, out int combination)
    {
        string message;
        combination = 0;
        if(device is PQAlert_PowerMonitor powerMonitor)
        {
            
            return "";

        }
        else if(device is PQAlert_iSense iSense)
        {
            combination = GenerateChartsISense((PqEventData_iSense)eventDataset, tempPath);
            message = $@"
                <div style='margin-top: 20px;'>
                <img src='cid:waveform1' alt='Waveform Chart 1' style='max-width:100%; margin-bottom:5px;' />";
            if(combination > 1)
            {
                message += @"
                <img src='cid:waveform2' alt='Waveform Chart 2' style='max-width:100%; margin-bottom:5px;' />";
            }

            if(combination == 4)
            {
                message += @"
                <img src='cid:waveform3' alt='Waveform Chart 3' style='max-width:100%; margin-bottom:5px;' />
                <img src='cid:waveform4' alt='Waveform Chart 4' style='max-width:100%; margin-bottom:5px;' />";
            }

            message += @"
                <img src='cid:rms1' alt='RMS1 Chart' style='max-width:100%;' />";

            if(combination > 2)
            {
                message += @"
                <img src='cid:rms2' alt='RMS2 Chart' style='max-width:100%;' />";
            }

            message +=@"
                    </div>
                    </div>";

            return message;
        }   
        return "";
    }
    #endregion
    #region WaveFormPNGHelperISense
    public void BuildWaveformChartISense(
    List<(double[] time, double[] values)> seriesList,
    string chartTitle,
    string outputPath,
    string[] seriesNames = null,
    bool showTicks = true,
    double VRMS = 0.0,
    bool RMSchart = false,
    bool combine = false,
    bool begining = false)

    {

        var model = new PlotModel { PlotMargins = new OxyThickness(40, 10, 10, 30), IsLegendVisible = true, Title = chartTitle, Background = OxyColor.FromArgb(255, 249, 249, 249), DefaultFont = "Barlow"};

        Legend legend = new Legend();
        legend.LegendPosition = LegendPosition.BottomCenter;
        legend.LegendPlacement = LegendPlacement.Outside;
        legend.LegendOrientation = LegendOrientation.Horizontal; 
        model.Legends.Add(legend);

        // X Axis (Time)
        var xAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            MajorGridlineStyle = LineStyle.Solid,
            MinorGridlineStyle = LineStyle.Dot,
            LabelFormatter = FormatTimeLabelISense,
            Title = ""
        };
        model.Axes.Add(xAxis);

        // Y Axis (Voltage in %)
        LinearAxis yAxis;
        if(RMSchart)
        {
            yAxis = new LinearAxis
            {
                Position = AxisPosition.Left,
                MajorGridlineStyle = LineStyle.Solid,
                Minimum = -20,
                Maximum = 140,
                LabelFormatter = v => $"{v} %",
                Title = ""
            };
        }
        else
        {
            yAxis = new LinearAxis
            {
                Position = AxisPosition.Left,
                MajorGridlineStyle = LineStyle.Solid,
                Minimum = -150,
                Maximum = 150,
                LabelFormatter = v => $"{v} %",
            };
        }


        model.Axes.Add(yAxis);

        model.Annotations.Add(new LineAnnotation
        {
            Y = 100,
            Type = LineAnnotationType.Horizontal,
            Color = OxyColors.Green,
            LineStyle = LineStyle.Dash,
            Text = ""
        });

        model.Annotations.Add(new LineAnnotation
        {
            Y = -100,
            Type = LineAnnotationType.Horizontal,
            Color = OxyColors.Green,
            LineStyle = LineStyle.Dash,
            Text = ""
        });

        var colors = new[] { OxyColors.Blue, OxyColors.Orange, OxyColors.Red };

        for(int i = 0; i < seriesList.Count; i++)
        {
            var (time, values) = seriesList[i];
            var series = new LineSeries
            {
                StrokeThickness = 2,
                Color = colors[i % colors.Length],
                LineStyle = LineStyle.Solid,
                Title = seriesNames != null && i < seriesNames.Length ? seriesNames[i] : $"Phase {i + 1}"
            };

            if(RMSchart)
            {
                // Add initial point
                series.Points.Add(new DataPoint(time[0], values[0] / VRMS * 100.0));

                for(int j = 1; j < Math.Min(time.Length, values.Length); j++)
                {
                    double prevVal = values[j - 1] / VRMS * 100.0;
                    series.Points.Add(new DataPoint(time[j], values[j-1] / VRMS * 100.0));
                    series.Points.Add(new DataPoint(time[j], values[j] / VRMS * 100.0));
                }
            }
            else
            {
                for(int j = 0; j < Math.Min(time.Length, values.Length); j++)
                {
                    double percent = (values[j] / (VRMS * Math.Sqrt(2))) * 100.0;
                    series.Points.Add(new DataPoint(time[j], percent));
                }
            }

            model.Series.Add(series);


            if(combine || begining)
            {
                var redCross = new ScatterSeries
                {
                    MarkerType = MarkerType.Cross,
                    MarkerStroke = OxyColors.Red,
                    MarkerStrokeThickness = 5,
                    MarkerSize = 6
                };

                double y = RMSchart
                    ? 100
                    : 0;
                var x = RMSchart? time[1] : time[32];
                redCross.Points.Add(new ScatterPoint(x, y));
                model.Series.Add(redCross);
            }

            if(combine || !begining)
            {
                var blueCross = new ScatterSeries
                {
                    MarkerType = MarkerType.Cross,
                    MarkerStroke = OxyColors.Blue,
                    MarkerStrokeThickness = 5,
                    MarkerSize = 6
                };

                var x = RMSchart ? time[time.Length - 2] : time[time.Length - 33];
                double y = RMSchart
                        ? 100
                        : 0;

                blueCross.Points.Add(new ScatterPoint(x, y));
                model.Series.Add(blueCross);
            }
        }

        // Export image
        PngExporter.Export(model, outputPath, 800, 400, 96);
    }

    private string FormatTimeLabelISense(double milliseconds)
    {
        TimeSpan ts = TimeSpan.FromMilliseconds(milliseconds);

        return ts.TotalDays >= 1 ? $"{(int)ts.TotalDays}d" :
               ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h" :
               ts.TotalMinutes >= 1 ? $"{(int)ts.TotalMinutes}m" :
               ts.TotalSeconds >= 1 ? $"{(int)ts.TotalSeconds}s" :
               $"{(int)milliseconds}ms";
    }

    public int GenerateChartsISense(PqEventData_iSense eventDataset, string outputDir)

    {
        const int maxChannelsPerChart = 3;
        int combination = 0;

        double VRMS = eventDataset.NominalRMSVoltage;
        string[] seriesNames = new[] { "Phase A", "Phase B", "Phase C" };

        double[][] startData = eventDataset.StartWaveFormData.Select(inner => inner.ToArray()).ToArray();
        double[][] endData = eventDataset.EndWaveFormData.Select(inner => inner.ToArray()).ToArray();
        double[][] RMSData = eventDataset.RmsData.Select(inner => inner.ToArray()).ToArray();

        if(startData == null || startData.Length < 2)
            return combination;

        bool isSplit = endData != null && endData.Length > 1 &&
                       (endData[0][0] - startData[0][^1]) > 1;

        bool isMultiChannel = startData.Length > maxChannelsPerChart + 1;

        List<(double[] time, double[] values)> ParseSeries(double[][] data)
        {
            var list = new List<(double[] time, double[] values)>();
            for(int i = 1; i < Math.Min(data.Length, 4); i++)
                list.Add((data[0], data[i]));
            return list;
        }

        List<(double[] time, double[] values)> ParseSeriesMultiChannel(double[][] data)
        {
            var list = new List<(double[] time, double[] values)>();
            for(int i = 4; i < Math.Min(data.Length, 7); i++)
                list.Add((data[0], data[i]));
            return list;
        }

        
        List<(double[] time, double[] values)> CombineSeries(double[][] startData, double[][] endData)
        {

            var combined = new List<(double[] time, double[] values)>();
            for(int i = 1; i < Math.Min(startData.Length, 4); i++)
            {
                var combinedTime = startData[0].Concat(endData?[0] ?? Array.Empty<double>()).ToArray();
                var combinedValues = startData[i].Concat(endData?[i] ?? Array.Empty<double>()).ToArray();
                combined.Add((combinedTime, combinedValues));
            }
            return combined;
        }

        List<(double[] time, double[] values)> CombineSeriesMultiChannel(double[][] startData, double[][] endData)
        {

            var combined = new List<(double[] time, double[] values)>();
            for(int i = 4; i < Math.Min(startData.Length, 7); i++)
            {
                var combinedTime = startData[0].Concat(endData?[0] ?? Array.Empty<double>()).ToArray();
                var combinedValues = startData[i].Concat(endData?[i] ?? Array.Empty<double>()).ToArray();
                combined.Add((combinedTime, combinedValues));
            }
            return combined;
        }

        //generate waveForms


        List<string> titles = new()  {
            "Voltage Waveform: Start of Power Quality Event", //0
            "Voltage Waveform: End of Power Quality Event", //1
            "Input Voltage Waveform: Start of Power Quality Event", //2
            "Input Voltage Waveform: End of Power Quality Event", //3
            "Ouptut Voltage Waveform: Start of Power Quality Event", //4
            "Output Waveform: End of Power Quality Event", //5
            "Voltage Waveform", //6
            "Input Voltate Waveform", //7
            "Output Voltage Waveform", //8
            "RMS Voltage", //9
            "Input RMS Voltage", //10
            "Output RMS Voltage"}; //11


        if(isSplit)
        {
            BuildWaveformChartISense(ParseSeries(startData), isMultiChannel? titles[2]: titles[0], outputDir + $@"\waveform1_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit, true);
            BuildWaveformChartISense(ParseSeries(endData), isMultiChannel ? titles[3] : titles[1], outputDir + $@"\waveform2_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit);
            BuildWaveformChartISense(ParseSeries(RMSData), isMultiChannel ? titles[10] : titles[9], outputDir + $@"\rms1_{eventDataset.EventId}.png", seriesNames, true, VRMS, true, true);
            combination = 2;

            if(isMultiChannel)
            {
                BuildWaveformChartISense(ParseSeriesMultiChannel(startData), titles[4], outputDir + $@"\waveform3_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit, true);
                BuildWaveformChartISense(ParseSeriesMultiChannel(endData), titles[5], outputDir + $@"\waveform4_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit);
                BuildWaveformChartISense(ParseSeriesMultiChannel(RMSData), titles[11], outputDir + $@"\rms2_{eventDataset.EventId}.png", seriesNames, true, VRMS, true, true);
                combination = 4;
            }

            return combination;
        }


        if(!isSplit)
        {
            BuildWaveformChartISense(CombineSeries(startData, endData), isMultiChannel ? titles[7] : titles[6], outputDir + $@"\waveform1_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit);
            BuildWaveformChartISense(ParseSeries(RMSData), isMultiChannel ? titles[10] : titles[9], outputDir + $@"\rms1_{eventDataset.EventId}.png", seriesNames, true, VRMS, true, true);
            combination = 1;

            if(isMultiChannel)
            {
                BuildWaveformChartISense(CombineSeriesMultiChannel(startData, endData), titles[8], outputDir + $@"\waveform2_{eventDataset.EventId}.png", seriesNames, true, VRMS, false, !isSplit);
                BuildWaveformChartISense(ParseSeriesMultiChannel(RMSData), titles[11], outputDir + $@"\rms2_{eventDataset.EventId}.png", seriesNames, true, VRMS, true, true);
                combination = 3;
            }
            return combination;
        }

        return combination;
    }
    #endregion
    #region User Management
    private void AddDevicesToUsers()
    {
        foreach(var user in usersFolder.GetNodesByType<PQAlert_User>().ToList())
        {
            AddDevicesToUser(user);

        }
    }
    private void AddDevicesToUser(PQAlert_User user)
    {

        foreach(var deviceDefinition in user.deviceDefinitions.GetNodesByType<PMNotification_Definition>().ToList())
        {
            bool stillExist = false;

            foreach(var device in devicesFolder.GetNodesByType<PMNotification_Device>().ToList())
            {
                if(device.BrowseName == deviceDefinition.BrowseName)
                {
                    stillExist = true;
                    deviceDefinition.nameToDisplay = device.nameToDisplay;
                    break;
                }
            }

            if(!stillExist) user.deviceDefinitions.Remove(deviceDefinition);
        }
        foreach(var device in devicesFolder.GetNodesByType<PMNotification_Device>().ToList())
        {
            if(user.deviceDefinitions.Get(device.BrowseName) == null)
            {
                PMNotification_Definition newDefinition = InformationModel.Make<PMNotification_Definition>(device.BrowseName);
                newDefinition.nameToDisplay = device.nameToDisplay;
                user.deviceDefinitions.Add(newDefinition);
            }
        }
    }
    [ExportMethod]
    public void PMNotification_CreateUser(string name, string lastName, string email, out string status)

    {

        if(string.IsNullOrEmpty(name) || string.IsNullOrEmpty(lastName) || !IsValidEmail(email))
        {
            status = "Incorrect values";
            return;
        }

        PQAlert_User newUser = InformationModel.Make<PQAlert_User>(name + lastName + Guid.NewGuid().ToString().Substring(0, 8));

        newUser.email = email;
        newUser.Name = name;
        newUser.LastName = lastName;
        newUser.nameToDisplay = name + " " + lastName;

        usersFolder.Add(newUser);
        AddDevicesToUser(newUser);
        status = "User added successfully";

    }
    [ExportMethod]
    public void PMNotification_DeleteUser(NodeId nodeId, out string status)
    {
        var user = InformationModel.Get(nodeId);

        usersFolder.Remove(user);
        status = "User removed successfully";
    }
    static bool IsValidEmail(string email)
    {
        try
        {
            var mail = new MailAddress(email);
            return mail.Address == email; // Ensures no extra spaces
        }
        catch
        {
            return false;
        }
    }
    private bool IsUserSubscribedToEvent(PQAlert_User user, string eventType, string deviceName)
    {
        if(!user.isActive)
            return false;

        var eventDefinition = user.eventsDefinitions.Get<PMNotification_Definition>(eventType);
        if(eventDefinition == null || !eventDefinition.Selected)
            return false;

        var deviceDefinition = user.deviceDefinitions.Get<PMNotification_Definition>(deviceName);
        if(deviceDefinition == null || !deviceDefinition.Selected)
            return false;

        return true;
    }
    #endregion
    #region Helpers
    private HttpClient CreateHttpClient(string username, string password, int timeoutMs)
    {
        var handler = new HttpClientHandler();

        if(!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
        {
            handler.Credentials = new NetworkCredential(username, password);
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(timeoutMs)
        };

        return client;
    }
    private bool IsHttpEnabled(PMNotification_Device device)
    {
        if(!device.httpEnable)
        {
            device.DeviceStatus.connectionStatus = 0;
            return false;
        }
        return true;
    }
    [ExportMethod]
    public void testDeleteLastEvent(NodeId deviceNodeId)
    {
        PMNotification_Device device = InformationModel.Get<PMNotification_Device>(deviceNodeId);
        device.PowerQualityEvents?.Children?.LastOrDefault().Delete();
    }
    private void UpdateLoopStatus(string phase, long loopTime, string deviceName ="", string eventType = "", [CallerMemberName] string methodName = "")
    {
        string time = DateTime.Now.ToString("HH:mm:ss");

        if(phase.ToLower() == "start")
        {
            statusString.Value = $"[{time}] ▶ {methodName}: Starting loop execution.";
        }
        else if(phase.ToLower() == "end")
        {
            statusString.Value = $"[{time}] ✅ {methodName} Execution completed. Loop time: {loopTime} ms. Waiting for next cycle.";
        }
        else
        {
            statusString.Value = $"[{time}] ℹ STATUS: {methodName} | {phase} | Processing device: {deviceName}" +
                           (string.IsNullOrWhiteSpace(eventType) ? "" : $" | Event: {eventType}");
        }
    }
    private static void ClearFolder(string folderPath)
    {
        if(!Directory.Exists(folderPath))
        {
            return;
        }
        foreach(var file in Directory.GetFiles(folderPath))
        {
            try
            {
                File.Delete(file);
            }
            catch { }
        }
    }
    private async Task<(bool, string)> TurnOnISenseLogsAsync(string ipAddress)
    {
        using(var httpClient = CreateHttpClient("superuser", "N4tV6FAj", 50000))
        {

            var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("enableStandAloneMode", "on"),
                new KeyValuePair<string, string>("updateButton", "Save")

            });

            var response = await httpClient.PostAsync($@"http://{ipAddress}/private/superuser.shtm", content);

            if(response.IsSuccessStatusCode)
            {
                return (true, "");
            }
            else
            {
                return (false, $@"TurnOnISenseLogs: {response.StatusCode}: {response.ReasonPhrase}");
            }

        }

    }
    #endregion
}
public class PowerEvent
{
    public int RecordIdentifier { get; set; }
    public string Event_Type { get; set; }
    public int Sub_Event_Code { get; set; }

    public DateTime Local_Timestamp { get; set; }
    public DateTime UTC_Timestamp { get; set; }
    public DateTime Association_Timestamp { get; set; }
    public string Event_Duration { get; set; }
    public float Min_or_Max { get; set; }
    public float Trip_Point { get; set; }
    public int WSB_Originator { get; set; }
    public float WorstRMS { get; set; }
    public static DateTime ParseTimestamp(int year, int monthDay, int hourMinute, int secMs, int microSec)
    {
        if(year == 0 || monthDay == 0 || hourMinute == 0) return DateTime.MinValue;

        string dateString = $"{year}-{monthDay / 100:D2}-{monthDay % 100:D2} {hourMinute / 100:D2}:{hourMinute % 100:D2}:{secMs / 1000:D2}.{secMs % 1000:D3}{microSec:D3}";
        DateTime dt = DateTime.ParseExact(dateString, "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
        dt = dt.AddTicks(microSec * 10);
        return dt;
    }
    public iSenseDetails iSenseDetails { get; set; }
}
public class iSenseDetails
{
public string NominalRMSVoltage { get; set; } = "";
public string scriptBlock { get; set; } = "";
}
[XmlRoot("eventsummaries")]
public class EventSummaries_iSenseInternal
{
    [XmlElement("eventsummary")]
    public List<EventSummary_iSenseInternal> Summaries { get; set; }
}
public class EventSummary_iSenseInternal
{
    [XmlElement("eventid")]
    public int EventId { get; set; }

    [XmlIgnore]
    public DateTimeOffset StartTime { get; set; }

    [XmlElement("starttime")]
    public string StartTimeRaw
    {
        get => StartTime.ToString("o"); // Optional: ISO 8601 format
        set
        {
            if(DateTimeOffset.TryParse(value, out var dto))
            {
                StartTime = dto;
            }
            else
            {
                StartTime = StartTime = DateTimeOffset.FromUnixTimeSeconds(0);
            }
        }
    }

    [XmlElement("duration")]
    public string Duration { get; set; }

    [XmlElement("worstcasermspct")]
    public float WorstCaseRmsPct { get; set; }

    [XmlElement("type")]
    public string Type { get; set; }
}
public static class DeviceTypeTranslator
{
    private static readonly Dictionary<int, string> _deviceTypeMap = new()
    {
        { 0, "" },
        { 1, "Power Monitor 5000" },
        { 2, "i-Sense" }
    };

    public static string GetLabel(int deviceType)
    {
        return _deviceTypeMap.TryGetValue(deviceType, out var label)
            ? label
            : "Unknown";
    }
}
public class DataParser_iSense
{
    public static string ExtractJson(string scriptContent)
    {
        var lines = scriptContent.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        var jsonLines = new List<string>();
        string currentVar = null;
        List<string> currentValueLines = new();
        bool insideArray = false;

        foreach(var raw in lines)
        {
            var line = raw.Trim();

            if(line.StartsWith("<script") || line.StartsWith("</script>") || string.IsNullOrWhiteSpace(line))
                continue;

            if(!insideArray)
            {
                var match = Regex.Match(line, @"^var\s+(\w+)\s*=\s*(.+)$");
                if(match.Success)
                {
                    currentVar = match.Groups[1].Value;
                    string value = match.Groups[2].Value.TrimEnd(';');

                    if(value.StartsWith("[") && !value.EndsWith("]"))
                    {
                        // Start of a multiline array
                        insideArray = true;
                        currentValueLines.Clear();
                        currentValueLines.Add(value);
                        continue;
                    }
                    else
                    {
                        string cleanedValue;

                        if(value.StartsWith("[") && value.EndsWith("]")) cleanedValue = value.Replace("\"", "");
                        else cleanedValue = TryConvertStringNumber(value);

                        jsonLines.Add($"\"{currentVar}\": {cleanedValue}");
                        currentVar = null;
                    }
                }
            }
            else if(insideArray && currentVar != null)
            {
                // Fix: ensure commas between inner arrays
                string cleaned = line.Trim();
                if(cleaned.StartsWith("[") && currentValueLines.Last().EndsWith("]"))
                {
                    currentValueLines[currentValueLines.Count - 1] += ","; // add comma
                }



                currentValueLines.Add(cleaned);

                if(line.Contains("];"))
                {
                    insideArray = false;

                    // Remove trailing ';'
                    string arrayValue = string.Join("\n", currentValueLines);
                    arrayValue = arrayValue.Replace("];", "]");
                    arrayValue = arrayValue.Replace("\"", "");
                    jsonLines.Add($"\"{currentVar}\": {arrayValue}");
                    currentVar = null;
                    currentValueLines.Clear();
                }
            }
        }

        return "{\n" + string.Join(",\n", jsonLines) + "\n}";
    }

    private static string TryConvertStringNumber(string value)
    {
        if(value.StartsWith("\"") && value.EndsWith("\""))
        {
            string inner = value.Trim('"');


            if(double.TryParse(inner, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var _))
            {
                return inner;
            }
        }
        return value; 
    }

    public static PqEventData_iSense ParsePqEventData(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        return JsonSerializer.Deserialize<PqEventData_iSense>(json, options);
    }
}
public class PqEventData_iSense
{
    public string SerialNumber { get; set; }
    public long EventId { get; set; }
    public string StartTime { get; set; }
    public string FormattedEventDuration { get; set; }
    public long EventDurationSecs { get; set; }
    public long EventDurationMicros { get; set; }
    public string EventType { get; set; }
    public double Frequency { get; set; }
    public double NominalRMSVoltage { get; set; }
    public List<double> MinRMSByChannel { get; set; }
    public List<double> MaxRMSByChannel { get; set; }
    public List<double> WcRMSByChannel { get; set; }
    public List<List<double>> StartWaveFormData { get; set; }
    public List<List<double>> EndWaveFormData { get; set; }
    public List<List<double>> RmsData { get; set; }
}




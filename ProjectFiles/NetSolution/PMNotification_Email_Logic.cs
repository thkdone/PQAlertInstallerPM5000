#region Using directives
using System.Collections.Generic;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using FTOptix.Core;
using FTOptix.NetLogic;
using SixLabors.ImageSharp.ColorSpaces;
using UAManagedCore;
using FTOptix.WebUI;
using FTOptix.SerialPort;
#endregion

public class PMNotification_Email_Logic : BaseNetLogic
{
    public override void Start()
    {
        ValidateCertificate();
        emailStatus = GetVariableValue("EmailSendingStatus");
        maxDelay = GetVariableValue("DelayBeforeRetry");
        maxDelay.VariableChange += RestartPeriodicTask;
    }

    public override void Stop()
    {
    }

    private void RestartPeriodicTask(object sender, VariableChangeEventArgs e)
    {
        if(e.NewValue < 10000 || e.NewValue == null)
        {
            Log.Warning("EmailSenderLogic", "Minimum delay before retrying should be 10 seconds");
            return;
        }

        retryPeriodicTask?.Cancel();
        retryPeriodicTask = new PeriodicTask(SendQueuedMessage, e.NewValue, LogicObject);
        retryPeriodicTask.Start();
    }

    [ExportMethod]
    public void SendEmail(string mailToAddress, string mailSubject, string mailBody, bool addWaves, int eventId, string wavesPath, int combination, out string status)
    {

        //Status added by default
        status = "Failed to send emial to " + mailToAddress + ". Check emial sender configuration";

        if(!InitializeAndValidateSMTPParameters())
            return;

        if(!ValidateEmail(mailToAddress, mailSubject, mailBody))
            return;

        var fromAddress = new MailAddress(senderAddress, "From");
        var toAddress = new MailAddress(mailToAddress, "To");

        smtpClient = new SmtpClient
        {
            Host = smtpHostname,
            Port = smtpPort,
            EnableSsl = enableSSL,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(fromAddress.Address, senderPassword)
        };
        var message = CreateEmailMessage(fromAddress, toAddress, mailBody, mailSubject, addWaves, eventId, wavesPath, combination);

        TrySendEmail(message, out status);
    }

    private MailMessageWithRetries CreateEmailMessage(MailAddress fromAddress, MailAddress toAddress, string mailBody, string mailSubject, bool addWaves, int eventId, string wavesPath, int combination = 0)
    {
        MailAddress fromAddressWithDescription = new MailAddress(fromAddress.Address, "Optix Notification Alert Service");
        var mailMessage = new MailMessageWithRetries(fromAddress, toAddress)
        {
            From = fromAddressWithDescription,
            Body = mailBody,
            Subject = mailSubject,
            BodyEncoding = System.Text.Encoding.UTF8,
            IsBodyHtml = true
        };

        var view = AlternateView.CreateAlternateViewFromString(mailBody, null, MediaTypeNames.Text.Html);

        LinkedResource waveform1;
        LinkedResource waveform2;
        LinkedResource waveform3;
        LinkedResource waveform4;
        LinkedResource rms1;
        LinkedResource rms2;

        if(addWaves)
        {
            waveform1 = new LinkedResource(wavesPath + $@"\waveform1_{eventId}.png", "image/png") { ContentId = "waveform1" };
            rms1 = new LinkedResource(wavesPath + $@"\rms1_{eventId}.png", "image/png") { ContentId = "rms1" };
            view.LinkedResources.Add(waveform1);
            view.LinkedResources.Add(rms1);


            if(combination > 1)
            {
                waveform2 = new LinkedResource(wavesPath +$@"\waveform2_{eventId}.png", "image/png") { ContentId = "waveform2" };
                view.LinkedResources.Add(waveform2);
            }
            if(combination > 2)
            {
                rms2 = new LinkedResource(wavesPath + $@"\rms2_{eventId}.png", "image/png") { ContentId = "rms2" };
                view.LinkedResources.Add(rms2);
            }
            if (combination > 3)
            {
                waveform3 = new LinkedResource(wavesPath + $@"\waveform3_{eventId}.png", "image/png") { ContentId = "waveform3" };
                view.LinkedResources.Add(waveform3);
                waveform4 = new LinkedResource(wavesPath + $@"\waveform4_{eventId}.png", "image/png") { ContentId = "waveform4" };
                view.LinkedResources.Add(waveform4);
            }

            mailMessage.AlternateViews.Add(view);
        }

        mailMessage.ReplyToList.Add(toAddress);
        return mailMessage;
    }

    private void TrySendEmail(MailMessageWithRetries message, out string status)
    {
        if(!CanRetrySendingMessage(message))
        {
            status = "Cannot retry sending the message";
            return;
        }

        using(message)
        {
            try
            {
                message.AttemptNumber++;
                status = "Sending Email";
                smtpClient.Send(message);

                emailStatus.Value = true;
                status = "Email sent successfully";
            }
            catch(SmtpException e)
            {
                emailStatus.Value = false;
                status = $"Email failed to send: {e.StatusCode} {e.Message}";

                if(CanRetrySendingMessage(message))
                    EnqueueFailedMessage(message);
            }
        }
    }

    private void SendQueuedMessage(PeriodicTask task)
    {
        if(failedMessagesQueue.Count == 0 || task.IsCancellationRequested)
            return;

        var message = failedMessagesQueue.Pop();

        if(CanRetrySendingMessage(message))
        {
            var retries = GetVariableValue("MaxRetriesOnFailure").Value;
            Log.Info($"Retry Sending email attempt {message.AttemptNumber} of {retries}");
            TrySendEmail(message, out var status);
        }
    }

    private void EnqueueFailedMessage(MailMessageWithRetries message)
    {
        failedMessagesQueue.Push(message);
    }

    private bool InitializeAndValidateSMTPParameters()
    {
        senderAddress = (string)GetVariableValue("SenderEmailAddress").Value;
        if(string.IsNullOrEmpty(senderAddress))
        {
            Log.Error("EmailSenderLogic", "Invalid Sender Email address");
            return false;
        }

        senderPassword = (string)GetVariableValue("SenderEmailPassword").Value;
        if(string.IsNullOrEmpty(senderPassword))
        {
            Log.Error("EmailSenderLogic", "Invalid sender password");
            return false;
        }

        smtpHostname = (string)GetVariableValue("SMTPHostname").Value;
        if(string.IsNullOrEmpty(smtpHostname))
        {
            Log.Error("EmailSenderLogic", "Invalid SMTP hostname");
            return false;
        }

        smtpPort = (int)GetVariableValue("SMTPPort").Value;
        enableSSL = (bool)GetVariableValue("EnableSSL").Value;

        return true;
    }

    private bool CanRetrySendingMessage(MailMessageWithRetries message)
    {
        var maxRetries = GetVariableValue("MaxRetriesOnFailure").Value;
        return maxRetries >= 0 && message.AttemptNumber <= maxRetries;
    }

    private class MailMessageWithRetries : MailMessage
    {
        public MailMessageWithRetries(MailAddress fromAddress, MailAddress toAddress)
            : base(fromAddress, toAddress)
        {

        }

        public int AttemptNumber { get; set; } = 0;
    }

    private IUAVariable GetVariableValue(string variableName)
    {
        var variable = LogicObject.GetVariable(variableName);
        if(variable == null)
        {
            Log.Error($"{variableName} not found");
            return null;
        }
        return variable;
    }

    private bool ValidateEmail(string recieverEmail, string emailSubject, string emailBody)
    {
        if(string.IsNullOrEmpty(emailSubject))
        {
            Log.Error("EmailSenderLogic", "Email subject is empty or malformed");
            return false;
        }

        if(string.IsNullOrEmpty(emailBody))
        {
            Log.Error("EmailSenderLogic", "Email body is empty or malformed");
            return false;
        }

        if(string.IsNullOrEmpty(recieverEmail))
        {
            Log.Error("EmailSenderLogic", "RecieverEmail is empty or null");
            return false;
        }
        return true;
    }

    private void ValidateCertificate()
    {
        if(System.Runtime.InteropServices.RuntimeInformation
                                               .IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux))
            ServicePointManager.ServerCertificateValidationCallback = (_, __, ___, ____) => { return true; };
    }

    private string senderAddress;
    private string senderPassword;
    private string smtpHostname;
    private int smtpPort;
    private bool enableSSL;

    private SmtpClient smtpClient;
    private PeriodicTask retryPeriodicTask;
    private IUAVariable maxDelay;
    private IUAVariable emailStatus;
    private readonly Stack<MailMessageWithRetries> failedMessagesQueue = new Stack<MailMessageWithRetries>();
}

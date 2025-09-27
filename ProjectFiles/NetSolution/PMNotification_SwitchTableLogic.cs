#region Using directives
using FTOptix.HMIProject;
using FTOptix.NetLogic;
using UAManagedCore;
using FTOptix.WebUI;
using FTOptix.SerialPort;
#endregion

public class PMNotification_SwitchTableLogic : BaseNetLogic
{
    public override void Start()
    {
        switchTable();
        // Insert code to be executed when the user-defined logic is started
    }

    public override void Stop()
    {
        // Insert code to be executed when the user-defined logic is stopped
    }

    [ExportMethod]
    public void switchTable()
    {
        if(Owner.Get("dataGridforDevice") != null) Owner.Get("dataGridforDevice").Delete();

        var selectedDevice = Owner.GetAlias("PMNotification_LogViewerInformation_Alias");
        if(selectedDevice != null)
        {
            if(selectedDevice is PQAlert_PowerMonitor)
            {
                var deviceDataGrid = InformationModel.Make<PMNotification_DataGridEventPowerMonitor>("dataGridforDevice");
                Owner.Add(deviceDataGrid);
            }
            else if(selectedDevice is PQAlert_iSense)
            {
                var deviceDataGrid = InformationModel.Make<PMNotification_DataGridEventISense>("dataGridforDevice");
                Owner.Add(deviceDataGrid);
            }
        }
    }

}

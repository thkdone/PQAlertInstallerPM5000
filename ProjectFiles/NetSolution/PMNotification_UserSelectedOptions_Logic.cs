#region Using directives
using System.Linq;
using FTOptix.HMIProject;
using FTOptix.NetLogic;
using UAManagedCore;
using FTOptix.WebUI;
using FTOptix.SerialPort;
#endregion

public class PMNotification_UserSelectedOptions_Logic : BaseNetLogic
{

    PQAlert_User user;
    int selectedOption; //0 - show devices, 1 - show Event Types

    public override void Start()
    {
        selectedOption = Owner.GetVariable("selectedOption").Value;
        refreshList();
        Owner.GetVariable("userNodeId").VariableChange += PMNotification_UserEventList_Logic_VariableChange;
    }

    public override void Stop()
    {
        Owner.GetVariable("userNodeId").VariableChange -= PMNotification_UserEventList_Logic_VariableChange;
    }

    private void PMNotification_UserEventList_Logic_VariableChange(object sender, VariableChangeEventArgs e)
    {
        refreshList();
    }
    [ExportMethod]
    public void refreshList()
    {
        user = InformationModel.Get<PQAlert_User>(Owner.GetVariable("userNodeId").Value);
        var bodyContainer = Owner.Get("body/vertical");
        bodyContainer.GetNodesByType<PMNotification_SelectListRow>().ToList().ForEach(bodyContainer.Remove);

        if(user == null) return;

        IUAObject location = null;

        if(selectedOption == 0) location = user.deviceDefinitions; else location = user.eventsDefinitions;

        foreach(PMNotification_Definition definition in location.GetNodesByType<PMNotification_Definition>())
        {
            //PowerMonitor

            if(selectedOption == 1 && (int)definition.DeviceType != 1) continue;
            if(selectedOption == 2 && (int)definition.DeviceType != 2) continue;

            PMNotification_SelectListRow newRow = InformationModel.Make<PMNotification_SelectListRow>(definition.BrowseName + Owner.BrowseName);
            newRow.SetAlias("PMNotification_SelectListRowAlias", definition);
            bodyContainer.Add(newRow);
        }

    }
}

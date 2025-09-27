#region Using directives
using System.IO;
using FTOptix.Core;
using FTOptix.HMIProject;
using FTOptix.NetLogic;
using FTOptix.Retentivity;
using UAManagedCore;
using FTOptix.SerialPort;
#endregion
public class PQAlertInstaller : BaseNetLogic
{
    [ExportMethod]
    public void Step2_InstallLibraryContent()
    {
        var targetFolder = InformationModel.Get(LogicObject.GetVariable("installationPath").Value);

        if(targetFolder == null || (targetFolder is not Folder && targetFolder is not ProjectFolder)) 
        { 
            targetFolder = Project.Current.Get("UI");
            Log.Info("PQAlertInstaller", "Target folder not defined or invalid. Falling back to default location: \"UI\"");
        }


        var PMLibrary = TemplateLibrary.ImportLibraryItem(targetFolder, NodeClass.ObjectType, "PQAlertEmailNotifierLibrary_v1", "PQAlert_v1");
        Log.Info("PQAlertInstaller", $"Library 'PQAlertEmailNotifier' successfully imported to: {Log.Node(PMLibrary)}");

        //ConfigureSolution

        IUANode rootFolder = targetFolder.Get("PQAlert_v1");
        IUANode devicesFolder = rootFolder.Get("Devices");
        IUANode usersFolder = rootFolder.Get("Users");
        IUANode engineLogic = rootFolder.Get("Engine/PMNotification_Engine_Logic");

        //updateRetentivityStorage

        var rsNodes = rootFolder.Get<RetentivityStorage>("Engine/PMNotification_RS").Nodes;
        rsNodes.Get("Users").Value = usersFolder.NodeId;
        rsNodes.Get("Devices").Value = devicesFolder.NodeId;
        rsNodes.Get("generalSettings").Value = rootFolder.Get("generalSettings").NodeId;
        

        //update Graphics

        rootFolder.GetVariable("UIObjects/PQAlert_UserManagement/objectSelector/objectsLocation").Value = usersFolder.NodeId;
        rootFolder.GetVariable("UIObjects/PQAlert_PMManagement/objectSelector/objectsLocation").Value = devicesFolder.NodeId;
        rootFolder.GetVariable("UIObjects/PQAlert_LogViewer/objectSelector/objectsLocation").Value = devicesFolder.NodeId;
        rootFolder.GetVariable("UIObjects/PQAlert_Main/emailServiceStatus").Value = rootFolder.Get("generalSettings/status").NodeId;
        rootFolder.GetVariable("UIObjects/PQAlert_Main/loopStatus").Value = engineLogic.Get("statusString").NodeId;
        

        //update engineProperty

        engineLogic.GetVariable("usersFolder").Value = usersFolder.NodeId;
        engineLogic.GetVariable("devicesFolder").Value = devicesFolder.NodeId;
        engineLogic.GetVariable("emailLogic").Value = rootFolder.Get("Engine/PMNotification_Email_Logic").NodeId;
        engineLogic.GetVariable("generalSettings").Value = rootFolder.Get("generalSettings").NodeId;
     


        //update MethodsCalls

        rootFolder.GetVariable(
            "Engine/UI/PMNotification_AddUserPopup/Button1/MouseClickEventHandler1/MethodsToCall/MethodContainer1/ObjectPointer").Value
            = engineLogic.NodeId;


        rootFolder.GetVariable(
            "UIObjects/PQAlert_UserManagement/Button1/MouseClickEventHandler1/MethodsToCall/MethodContainer1/ObjectPointer").Value
            = engineLogic.NodeId;

        Log.Info("PQAlertInstaller", "Library content configured successfully.");
        Log.Info("PQAlertInstaller", "Installation complete. You can now start using the library. Please refer to the user manual for further guidance.");

    }

    [ExportMethod]
    public void Step1_InstallNuGetDependencies()
    {


        var basePath = new ResourceUri("%PROJECTDIR%\\NetSolution").Uri;
        var projectName = Project.Current.BrowseName;
        var csprojPath = Path.Combine(basePath, projectName + ".csproj");

        if(!File.Exists(csprojPath))
        {
            Log.Error("PQAlertInstaller", $"Project file not found at: {csprojPath}. Installation aborted. Please contact Rockwell Support.");
            return;
        }

        string content = File.ReadAllText(csprojPath);

        if(content.Contains("OxyPlot.ImageSharp"))
        {
            Log.Info("PQAlertInstaller", "NuGet package 'OxyPlot.ImageSharp' is already referenced. Skipping installation step.");
            return;
        }


        string toInsert = @"
                <ItemGroup>
                    <PackageReference Include=""OxyPlot.ImageSharp"" Version=""2.2.0"" />
                    </ItemGroup>
                </Project>";

        content = content.Replace("</Project>", toInsert);

        File.WriteAllText(csprojPath, content);

        Log.Info("PQAlertInstaller", "NuGet reference for 'OxyPlot.ImageSharp' (v2.2.0) added to the project.");
        Log.Info("PQAlertInstaller", "Step 1 completed. Please proceed with Step 2 to finalize the installation.");
    }
}



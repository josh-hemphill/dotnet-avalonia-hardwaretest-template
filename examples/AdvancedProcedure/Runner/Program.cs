using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using OpenTap;

if (args is ["demo", "authoring" or "operator"])
    return ProcedureDemo.Launch(args[1]);

if (args is ["generate", var programDirectory])
{
    _ = Directory.CreateDirectory(programDirectory);
    ProcedurePlan.Create().Save(Path.Combine(programDirectory, ProcedurePlan.PlanName));
    return 0;
}

if (args is ["inspect", var planPath])
{
    new OpenTapHostCatalog(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger).EnsurePlugins();
    var plan = TestPlan.Load(Path.GetFullPath(planPath));
    plan.ChildTestSteps.OfType<FixtureProcedureStep>().Single().ValidateConfiguration().Describe(Console.Out);
    return 0;
}

if (args is ["authoring-workspace", var sourceDirectory, var workspace])
{
    ProcedureWorkspace.Create(sourceDirectory, workspace);
    return 0;
}

if (args is ["stage", var source, var app, var data])
{
    _ = ProcedureWorkspace.Stage(source, app, data);
    return 0;
}

if (args is ["simulate", var simulationApp, var simulationData, .. var responses])
    return await ProcedureVerification.SimulateAsync(simulationApp, simulationData, responses);

if (args is ["verify", var applicationDirectory, var dataDirectory])
{
    await ProcedureVerification.RunAsync(applicationDirectory, dataDirectory);
    return 0;
}

Console.Error.WriteLine("Usage: demo <authoring|operator> | generate <program-directory> | inspect <TapPlan> | authoring-workspace <program-directory> <empty-workspace> | stage <program-directory> <app-directory> <data-directory> | simulate <app-directory> <data-directory> [response ...] | verify <app-directory> <data-directory>");
return 2;

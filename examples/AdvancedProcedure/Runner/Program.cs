using HardwareTest.Core.Settings;
using HardwareTest.Examples.AdvancedProcedure;
using HardwareTest.OpenTap.Host;
using OpenTap;

#if !EXTERNAL_PRODUCT
if (args is ["demo", "authoring" or "operator"])
    return ProcedureDemo.Launch(args[1]);

const string demo = "demo <authoring|operator> | ";
#else
const string demo = "";
#endif

#if ADVANCED_FIXTURE
if (args is ["generate", var programDirectory])
{
    _ = Directory.CreateDirectory(programDirectory);
    ProcedurePlan.Create().Save(Path.Combine(programDirectory, ProcedurePlan.PlanName));
    return 0;
}
#endif

if (args is ["generate-product", var productProgram])
{
    var path = Path.Combine(productProgram, ProcedurePlan.PlanName);
    // A saved/edited plan is authoritative. Seed the exercise only once.
    var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
        ProcedurePlan.Create(product: true).Save(pending);
        File.Move(pending, path);
    }
    catch (IOException error)
    {
        Console.Error.WriteLine($"Could not seed a new product plan at '{path}'. {error.Message}");
        return 1;
    }
    finally
    {
        File.Delete(pending);
    }
    return 0;
}

if (args is ["inspect", var planPath])
{
    new OpenTapHostCatalog(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger).EnsurePlugins();
    var plan = TestPlan.Load(Path.GetFullPath(planPath));
    plan.ChildTestSteps.OfType<FixtureProcedureStep>().Single().ValidateConfiguration().Describe(Console.Out);
    return 0;
}

try
{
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

    if (args is ["prepare-point-failure", var originalProgram, var editedWorkspace, var authoringHome])
    {
        ProcedureWorkspace.Create(originalProgram, editedWorkspace);
        ProcedureVerification.VerifyAuthoringEdit(editedWorkspace, authoringHome);
        return 0;
    }
}
catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

if (args is ["simulate", var simulationApp, var simulationData, .. var responses])
    return await ProcedureVerification.SimulateAsync(simulationApp, simulationData, responses);

if (args is ["verify-product", var installedStation, var smokeRun, .. var options]
    && (options is [] or ["--edited"]))
{
    await ProcedureVerification.VerifyProductAsync(installedStation, smokeRun, edited: options.Length != 0);
    return 0;
}

#if ADVANCED_FIXTURE
if (args is ["verify", var applicationDirectory, var dataDirectory])
{
    await ProcedureVerification.RunAsync(applicationDirectory, dataDirectory);
    return 0;
}

const string fullCommands = "generate <program-directory> | verify <app-directory> <data-directory> | ";
#else
const string fullCommands = "";
#endif
Console.Error.WriteLine($"Usage: {demo}{fullCommands}generate-product <program-directory> | inspect <TapPlan> | authoring-workspace <program-directory> <empty-workspace> | stage <program-directory> <app-directory> <data-directory> | simulate <app-directory> <data-directory> [response ...] | verify-product <station> <smoke-run-directory> [--edited] | prepare-point-failure <program-directory> <new-workspace> <authoring-home>");
return 2;

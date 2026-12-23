# Check the Windows x64 VISA runtime

Use this optional check on an installed physical station after saving the native GPIB routes. It can diagnose a fresh Windows image before you try to open an instrument. Keep simulation stations in mock mode.

## Run the check

1. Use the approved Windows x64 Operator installation with its [machine policy](windows-machine-policy.md) and physical admission settings. Save the [native GPIB endpoint list](station-transport-and-acceptance.md#commission-native-gpib-on-a-station) and restart Operator. Leave the bench idle.
2. In **Instruments**, select **Check VISA runtime**. Read the diagnostic under **Instrument setup**. Use this same button for an offline-qualified installation. The check uses its bound station data folder. Saving changes to the configured controllers invalidates the displayed inventory even while another page is open. Return to Instruments and check again.
3. To check a standard deployment from PowerShell, close Operator and run the following from the installation directory. Replace the plan path with the installed program. If the program has additional plugin directories, pass their paths under `seed\plugins` after the plan and before the final flag.

```powershell
$plan = (Resolve-Path '.\app\Programs\meter\meter.TapPlan').Path
& .\app\HardwareTest.exe --deployment-validate-native $plan --visa-preflight | Out-Host
$LASTEXITCODE
```

The command first validates the plan against the seed using mock factories. A passive validation error stops the command. Only the final flag requests runtime verification. The runtime check uses the boards in the installed `data\settings.json`. Both the seed and installed configuration must select real VISA with no scripted profile. A mock environment override also prevents the check. Build inspection and smoke runs remain passive or simulated.

## Interpret the result

| Runtime result | Command exit | Next step |
| --- | --- | --- |
| Available | 0 | VISA listed every configured controller interface. Follow the station's normal qualification procedure before use. |
| MissingProvider | 1 | Install or enable the approved x64 vendor VISA.NET runtime with IVI VISA Shared Components from your offline media. |
| LoadFailure | 1 | Verify the Operator process and vendor binaries are x64. Repair missing or mismatched shared components and dependencies, then restart Operator. |
| ControllerUnavailable | 1 | Check the named board, such as `GPIB2::INTFC`, in the vendor utility. Verify the controller driver, board number and VISA interface enablement. |
| Unverified | 2 | Read the reason. Check the platform, saved mode, configured controllers and station policy. Retry on an idle physical station. If the inventory is unsupported or times out, verify it in the vendor utility. |

The optional check runs in an isolated process with a 15-second timeout. It checks enabled IVI VISA.NET registrations and asks the resource manager for GPIB interface names only. The application opens no VISA session and sends no instrument query, clear or reset. A provider may initialize its driver during enumeration. Missing interface names describe what VISA exposes. They cannot prove a controller is absent. A successful check leaves the instruments, identity, wiring, command support and safety procedures unverified.

If a check fails or times out, Operator requests termination and waits up to two seconds for confirmation. If exit is still unconfirmed, **keep the station idle**. Operator blocks new runs, mode changes and other exclusive bench actions until it confirms exit. Leave Operator open and wait for the exit notice. The command line returns 2 when exit is unconfirmed and cannot enforce an Operator lock. Keep Operator closed in that case. Before restarting Operator, retrying or using a vendor utility, have station support confirm that the inventory helper has exited and the provider is ready. Restarting the application alone cannot establish this.

## Qualification and rollback

Full pull request CI stages the published Windows x64 Operator with temporary seed and station settings. It validates a simulation plan without running it, checks mock and scripted refusals, and requires the isolated helper to report missing physical station approval. The clean runner stops before provider lookup. Separate automated tests inject provider and controller responses.

After merge and before rollout, validate the installed release on an approved clean x64 image with missing components, an image with the controller driver or board mapping unavailable, and a provisioned station. Compare the reported interfaces with the vendor utility. Confirm that mock and scripted settings yield **Unverified** without invoking the vendor runtime.

The check saves no setting or commissioning result. Omit `--visa-preflight` to restore the original passive command, or skip the button. If a runtime update needs rollback, stop station processes, restore the site's previously approved driver and VISA runtime set, and repeat station qualification before service.

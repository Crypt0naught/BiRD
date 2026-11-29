# Nest installation and update behavior

The integrated Host-A preview attempt on 2026-11-08 rolled back when an old
Nest monitor kept its installed application directory open. A second scoped
attempt closed that exact monitor normally and installed successfully. Preserve
both deployment receipts; the first attempt was not an installed preview.

`Install-BRDEndpoint.ps1` now identifies running monitor processes by the exact
installed executable path. It excludes the registered service worker and other
Nest installations. It requests normal window closure and waits up to 15 seconds;
it never kills a process. Unknown paths, headless processes, refusal and timeout
abort before service shutdown and application replacement. Closing the monitor
also closes any Viewer connections launched by that monitor.

The script also waits for the stopped service worker to exit before copying its
application files. The combined installer previously skipped an already installed
Nest; it now invokes the same endpoint installer with `-UpdateOnly`. This mode
keeps the registered service command line, ports, state directory and existing
Caddy settings. Deployment setting changes remain available separately in Nest.
Direct endpoint package reinstallation uses the same monitor guard. Uninstall
closes the installed monitor normally as well; proxy-only setting changes do not.

## Launch an existing Nest update through BiRD

On the Nest computer, stage the verified Nest Setup release and its SHA-256.

```powershell
$launch = .\New-BRDNestUpdateLauncher.ps1 -Installer C:\Releases\BiRD-NestSetup-1.0.52-win-x64.exe -Sha256 RELEASE_SHA256
$launch.runCommand
```

Keep the installer in a folder Windows Explorer can access, such as the release
workspace or Downloads. The launcher is staged in Documents by default.
Use `-StageRoot` to choose another existing folder visible to Explorer. Packaged
Codex can redirect new AppData files to its private view, so avoid staging the
release under AppData.

Open Windows Run through BiRD, focus its Open field, and enter the generated
command. Confirm the full launcher path is present before submitting it.
The short command fits the Run dialog. The launcher checks the installer hash
again and starts Nest-only Setup through normal Windows elevation. Read
`$launch.resultPath` for the process ID and final exit status. If the receipt is
missing, check `$launch.logPath` for shell startup errors. Confirm the Nest
service and live download manifest after setup finishes. For a launch test,
stage with `-VerifyOnly` to run the installer's payload check without installing.

## Installer monitor regression checks

```powershell
.\tests\NestInstallerMonitor.Tests.ps1
```

These checks load only the real guard function from the installer AST and use
disposable process fixtures. They do not stop installed services or close real
windows. The already deployed frozen `0d8d072` preview does not contain this later
installer change. New packages built from the updated source include it; existing
downloaded installers must be rebuilt/replaced to acquire the fix. Public release
and full installer upgrade acceptance remain separate from these regression checks.

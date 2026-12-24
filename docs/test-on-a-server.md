# Testing on a server that hosts other websites

There are two ways: install GenixDeploy on the server and deploy to "This computer", or run it on your own computer and
connect to the server. Both use the same steps, except step 2.

This deploys the sample apps to a real server under names and ports of their own, then removes them again. Other websites
are only read, never changed. Allow about 20 minutes.

## What GenixDeploy changes on the server

| Item | Name in this test |
| --- | --- |
| Two websites and two application pools | `GenixTest-api`, `GenixTest-web` |
| GenixDeploy itself, when you install it there | `C:\Program Files\GenixDeploy`, `C:\ProgramData\DeployAgent` |
| One folder | `C:\inetpub\DeployAgent\GenixTest` |
| A temporary upload folder, removed afterwards | `C:\ProgramData\DeployAgent-…` |
| A lock file, removed when the connection ends | `C:\ProgramData\DeployAgent.lock` |
| Firewall rules, only when you turn that option on | `GenixDeploy-GenixTest-api`, `GenixDeploy-GenixTest-web` |

It refuses to continue when a website, an application pool or a port is already used by something else.

**Do not use "Enable features…" or "Choose installer…" for this test.** Those change the whole server and can stop every
website for a moment. If the server check reports something missing, stop and plan it for a quiet time. The samples need the
ASP.NET Core Hosting Bundle for .NET 10 and the IIS URL Rewrite module, so this can happen on a server with older apps.

## 1. Prepare

On the server, in PowerShell as administrator, save the IIS configuration and note which websites run:

```powershell
& "$env:windir\System32\inetsrv\appcmd.exe" add backup GenixTest-before
```

```powershell
Import-Module WebAdministration; Get-Website | Select-Object name, state, physicalPath | Export-Csv "$env:USERPROFILE\sites-before.csv" -NoTypeInformation
```

Show the thumbprints of the server's certificates:

```powershell
Get-ChildItem Cert:\LocalMachine\My | Format-List Subject, NotAfter, Thumbprint
```

## 2a. Install GenixDeploy on the server

1. Copy `GenixDeploy-0.7.0.msi` to the server and run it. Windows warns about an unknown publisher, because the installer is
   not signed. The installer copies files and creates two shortcuts. It does not touch IIS, and the server needs no restart.
2. Start GenixDeploy from the Start menu. It asks for administrator rights.
3. Continue with step 3 and choose **This computer**. The samples are in `C:\Program Files\GenixDeploy\samples`.

## 2b. Or connect from your own computer

1. In GenixDeploy, open **Servers** and edit the server.
2. Choose **Test connection**. It reports a certificate that is not trusted, and has not signed in yet.
3. Compare the thumbprint with the one from the server. Continue only if they are the same.
4. Choose **Accept only this certificate**. The test runs again and should say **Connected**, with administrator rights.
5. Choose **Save**.

## 3. Deploy the samples

1. Create a project named `GenixTest` and choose **This computer** (2a) or the saved server (2b).
2. **Server:** IIS, the Hosting Bundle for .NET 10 and URL Rewrite must be ready.
3. **Files:** choose the folders `samples\SampleApi` and `samples\sample-web` from the installation (2a), or `samples\SampleApi\publish`
   and `samples\sample-web\dist` from the source code (2b).
4. **Database:** choose "The app has no database, or I set it up myself". The sample page then shows an error instead of a
   message; the health path still works.
5. **Websites:** enter two unused ports, such as `45080` and `45081`, and **turn off "Open both ports in Windows Firewall"**
   so that the samples are not reachable from outside. On the server itself, enter `localhost` as the public host.
6. **Connection:** enter `/health` as the health path.
7. **Review:** check that everything is named `GenixTest`, and that it says the other websites stay as they are. Then deploy.

**Expected:** all tests pass when GenixDeploy runs on the server. From your own computer, the tests on the server pass and the
others show warnings, because the firewall is closed. "Other websites still run" passes in both cases.

## 4. Test an update and a failure

1. Deploy the project again. The websites switch to a new release folder.
2. On the **Settings** step, add `Logging:LogLevel:Default` with the value `Nonsense` and deploy again. The backend cannot
   start, GenixDeploy explains why, and **Undo** brings the earlier release back.
3. Only when you connect from your own computer: remove that setting, deploy once more, and disconnect your network for about five minutes while files are copied. When the network is back, GenixDeploy
   should reconnect and undo the changes, or say what is left if it could not. A new deployment can be refused for up to
   five minutes, until the server has ended the lost session.

## 5. Clean up

On the server, in PowerShell as administrator. Each command names exactly what this test created:

```powershell
Import-Module WebAdministration; Remove-Website -Name GenixTest-api; Remove-Website -Name GenixTest-web
```

```powershell
Remove-WebAppPool -Name GenixTest-api; Remove-WebAppPool -Name GenixTest-web
```

```powershell
Remove-Item -LiteralPath C:\inetpub\DeployAgent\GenixTest -Recurse
```

If you installed GenixDeploy only for this test, uninstall it in **Settings > Apps**. That keeps its projects, history and logs in
`C:\ProgramData\DeployAgent`; delete that folder too if you do not need them.

Compare the websites with the list from the start. This prints nothing when all is as before:

```powershell
Compare-Object (Import-Csv "$env:USERPROFILE\sites-before.csv") (Get-Website | Select-Object name, state, physicalPath) -Property name, state, physicalPath
```

Restore the backup only if something is wrong. It resets the configuration of **all** websites to the moment of the backup:

```powershell
& "$env:windir\System32\inetsrv\appcmd.exe" restore backup GenixTest-before
```

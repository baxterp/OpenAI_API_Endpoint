# OpenAI API Endpoint

A localhost-only OpenAI-compatible endpoint and dashboard for use as a custom Visual Studio Copilot Chat model provider.

## Local API key configuration

To supply an OpenAI API key from a local settings file, create `appsettings.Local.json` with an `OpenAI:ApiKey` value. `appsettings.Local.json` is excluded from Git. This configuration key takes precedence over any legacy key saved in dashboard data. Ensure the local settings file is included beside the published application files when deploying; it will not be available when publishing from a clean checkout that does not contain the ignored file.

## IIS deployment

The IIS worker process normally runs under an application-pool identity. That identity may resolve `%LOCALAPPDATA%` to:

```text
C:\Windows\System32\config\systemprofile
```

The application must be given a writable data directory so it can persist dashboard settings, encrypted API-key data, model pricing, usage totals, and request activity.

### 1. Create a data directory

For example, create:

```text
C:\ProgramData\OpenAI API Endpoint
```

### 2. Grant the application pool Modify permission

In **IIS Manager**:

1. Open **Application Pools** and note the pool used by the endpoint site.
2. Right-click the data directory and select **Properties → Security → Edit → Add**.
3. Enter `IIS AppPool\YourPoolName`, replacing `YourPoolName` with the exact application-pool name.
4. Select **Check Names**.
5. Grant the identity **Modify** permission and apply it to the folder, subfolders, and files.

An elevated Command Prompt can do the same:

```cmd
mkdir "C:\ProgramData\OpenAI API Endpoint"
icacls "C:\ProgramData\OpenAI API Endpoint" /grant "IIS AppPool\YourPoolName:(OI)(CI)M"
```

Replace `YourPoolName` with the actual pool name.

### 3. Configure the data-directory environment variable

Set this environment variable for the IIS application:

```text
OPENAI_ENDPOINT_DATA_DIR=C:\ProgramData\OpenAI API Endpoint
```

In IIS Manager, this can be configured through the site’s **Configuration Editor** under `system.webServer/aspNetCore` → `environmentVariables`. Depending on the hosting setup, it may instead be configured in the published `web.config` or through the server’s environment configuration.

The application uses this directory for `dashboard-data.json`. If the variable is not set, it falls back to the current Windows identity’s Local Application Data directory.

### 4. Redeploy and recycle IIS

After publishing the updated application and setting the environment variable:

1. Deploy the new publish output to the IIS site directory.
2. Recycle the application pool, or restart the site.
3. Open the dashboard and save settings again.

If the logs still reference `C:\Windows\System32\config\systemprofile`, the new application files or environment variable have not been picked up by the running IIS process.

## Data Protection and API keys

The OpenAI API key is protected at rest using ASP.NET Core Data Protection. Keep the Data Protection key storage available to the same IIS identity across restarts. If the application is redeployed under a different identity or the Data Protection keys are deleted, an existing encrypted API key may no longer be readable; save the key again in the dashboard.

Never commit API keys or other secrets to source control.

## Troubleshooting IIS errors

- **HTTP 500 with an HTML response:** the browser received the ASP.NET error page instead of JSON. Check the application log or Event Viewer for the underlying exception.
- **Access denied for `systemprofile`:** configure `OPENAI_ENDPOINT_DATA_DIR`, grant the app-pool identity Modify permission, deploy the updated build, and recycle IIS.
- **Settings do not persist:** verify the configured directory exists and that the app-pool identity can create and replace files there.
- **IIS logs:** check **Event Viewer → Windows Logs → Application** for entries from **IIS AspNetCore Module V2**, **.NET Runtime**, or the application around the failed request.

The endpoint remains restricted to localhost connections by the application.

using System.ComponentModel;
using System.Text.Json;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private Task InstallAndroidClient()
    {
        try
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "Android");
            using var dialog = new AndroidInstallWindow(AndroidClientStore.Open(bundled, stateDirectory), publish: async (apk, cancellation) =>
            {
                await Task.Run(() => AndroidClientStore.Publish(apk, bundled, stateDirectory, cancellation), cancellation);
                return AndroidClientStore.Open(bundled, stateDirectory);
            }, publishTv: async (apk, cancellation) =>
            {
                await Task.Run(() => AndroidClientStore.Publish(apk, bundled, stateDirectory, cancellation, television: true), cancellation);
                return AndroidClientStore.Open(bundled, stateDirectory);
            });
            dialog.ShowDialog(this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or JsonException or ArgumentException)
        { MessageBox.Show(this, ex.Message, "Android client", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        return Task.CompletedTask;
    }
}

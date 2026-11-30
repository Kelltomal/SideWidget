using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SideWidget.Core;

namespace SideWidget.App;

public sealed partial class MainWindow
{
    async Task<object> ShowRemotePlayer(Uri address)
    {
        var window = new Window { Title = DesktopLanguage.Text("SideWidget — пульт музыки") };
        var view = new WebView2();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var closed = false;
        void CloseWithParent(object sender, WindowEventArgs args) { if (!closed) window.Close(); }
        Closed += CloseWithParent;
        window.Closed += (_, _) =>
        {
            closed = true;
            loaded.TrySetCanceled();
            Closed -= CloseWithParent;
            view.Close();
        };
        view.Loaded += (_, _) => loaded.TrySetResult();
        window.Content = view;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(520, 760));
        window.Activate();
        try
        {
            await loaded.Task.WaitAsync(timeout.Token);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(BundledBrowser.Folder(),
                Path.Combine(controller.Store.DirectoryPath, "RemotePlayerWebView2"),
                new CoreWebView2EnvironmentOptions()).AsTask(timeout.Token);
            if (closed) return new { };
            await view.EnsureCoreWebView2Async(environment).AsTask(timeout.Token);
            if (closed) return new { };
            var core = view.CoreWebView2;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            bool SameOrigin(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var target) &&
                target.GetLeftPart(UriPartial.Authority) == address.GetLeftPart(UriPartial.Authority);
            core.NavigationStarting += (_, e) => e.Cancel = !SameOrigin(e.Uri);
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (!closed && !e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    window.Content = new TextBlock { Text = DesktopLanguage.Text("Не удалось открыть защищённый пульт. Проверьте связь по LAN и доверие к сертификату на этом ПК."), Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap };
            };
            core.Navigate(address.AbsoluteUri);
            return new { };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (closed) return new { };
            window.Close();
            throw new CommandFault("remote", "Не удалось открыть окно пульта SideWidget.");
        }
    }
}

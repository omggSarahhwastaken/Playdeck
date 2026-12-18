using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Playdeck.Services;

namespace Playdeck
{
    public partial class LoginWindow : Window
    {
        public string SessionCookie { get; private set; }
        private bool _done;

        public LoginWindow()
        {
            InitializeComponent();
            Loaded += async (s, e) => await InitAsync();
            Closed += (s, e) =>
            {
                try { Browser.Dispose(); } catch { }
            };
        }

        private async Task InitAsync()
        {
            try
            {
                await Store.ClearWebViewProfileIfMarkedAsync();
                var env = await CoreWebView2Environment.CreateAsync(null, Store.WebViewDir);
                await Browser.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                Browser.Visibility = Visibility.Collapsed;
                ErrorPanel.Visibility = Visibility.Visible;
                ErrorText.Text = ex is WebView2RuntimeNotFoundException
                    ? "The in-app login needs the WebView2 runtime, which comes with Microsoft Edge. It is not installed on this PC. Install Edge, then try again."
                    : "Could not open the Roblox login page (" + ex.Message + ").";
                return;
            }

            Browser.CoreWebView2.NavigationStarting += (s, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
                {
                    e.Cancel = true;
                    return;
                }
                string host = uri.Host;
                if (!host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)
                    && !host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                        return;
                    try
                    {
                        System.Diagnostics.Process.Start(
                            new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    }
                    catch { }
                }
            };
            Browser.CoreWebView2.NavigationCompleted += async (s, e) => await CheckForSessionAsync();
            Browser.Source = new Uri("https://www.roblox.com/login");
            await CheckForSessionAsync();
        }

        private async Task CheckForSessionAsync()
        {
            if (_done || Browser.CoreWebView2 == null) return;
            try
            {
                var cookies = await Browser.CoreWebView2.CookieManager
                    .GetCookiesAsync("https://www.roblox.com");
                var session = cookies.FirstOrDefault(c => c.Name == ".ROBLOSECURITY");
                if (session != null && !string.IsNullOrEmpty(session.Value))
                {
                    _done = true;
                    SessionCookie = session.Value;
                    DialogResult = true;
                }
            }
            catch { }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}

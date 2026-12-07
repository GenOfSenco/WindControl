#if DESIGN_PREVIEW
using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace WindControl;

internal sealed class DesignPreviewForm : Form
{
    private const string PreviewAddress = "https://windcontrol-preview.local/";
    private readonly string source;
    private readonly WebView2 web = new WebView2();
    private readonly Timer timer = new Timer { Interval = 850 };
    private DateTime revision;

    internal DesignPreviewForm(string source)
    {
        this.source = source;
        Text = "WindControl · Клиент · Живое превью";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1320, 815);
        MinimumSize = new Size(650, 435);
        BackColor = Color.FromArgb(8, 9, 12);
        web.Dock = DockStyle.Fill;
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);
        Shown += (_, __) => Initialize();
        timer.Tick += (_, __) =>
        {
            var modified = File.GetLastWriteTimeUtc(source);
            if (modified == revision || modified == DateTime.FromFileTimeUtc(0)) return;
            revision = modified;
            web.Reload();
        };
        FormClosed += (_, __) => timer.Dispose();
    }

    private async void Initialize()
    {
        try
        {
            string data = Path.Combine(Path.GetDirectoryName(source), "artifacts", "organism-webview-data");
            var environment = await CoreWebView2Environment.CreateAsync(null, data);
            await web.EnsureCoreWebView2Async(environment);
            var core = web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += (_, args) => { args.Cancel = args.Uri != PreviewAddress; };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                if (args.Request.Uri == PreviewAddress)
                {
                    try
                    {
                        args.Response = environment.CreateWebResourceResponse(new MemoryStream(File.ReadAllBytes(source)), 200, "OK",
                            "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
                        return;
                    }
                    catch (IOException) { }
                }
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(), 404, "Not Found", "");
            };
            revision = File.GetLastWriteTimeUtc(source);
            core.Navigate(PreviewAddress);
            timer.Start();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.GetBaseException().Message, "WindControl · Превью"); }
    }
}
#endif

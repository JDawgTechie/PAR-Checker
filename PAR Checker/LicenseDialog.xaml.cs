using System.IO;
using System.Windows;

namespace ParChecker;

public partial class LicenseDialog : Window
{
    public LicenseDialog()
    {
        InitializeComponent();
        WindowChromeService.Attach(this, Frame);
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this, App.Settings.Dark);
        LicenseText.Text = ReadLicense("ParChecker.License") + Environment.NewLine + Environment.NewLine +
            "File Explorer helper" + Environment.NewLine + Environment.NewLine + ReadLicense("ParChecker.Explorer.Licenses");
    }

    private static string ReadLicense(string name)
    {
        using var stream = typeof(LicenseDialog).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The license resource '{name}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => DialogResult = true;
}

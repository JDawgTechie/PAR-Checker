using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace ParChecker;

internal enum ExplorerRegistrationState { Unregistered, Current, NeedsUpdate }

internal static partial class ExplorerIntegration
{
    private const string Classes = @"Software\Classes";
    private const string Capabilities = @"Software\ParChecker\Capabilities";
    private const string RegisteredApps = @"Software\RegisteredApplications";
    private const string Associations = Capabilities + @"\FileAssociations";
    private const string ClassId = "{39840421-663B-4D40-92CE-FA2135FFF897}";
    private const string Server = @"CLSID\" + ClassId;
    private const string CreateVerb = @"\shell\ParChecker.Create";
    private const string OpenVerb = @"\shell\ParChecker";
    private const string PreviousVerifyVerb = @"\shell\ParChecker.Verify";
    private const string PreviousAppName = "ParChecker";
    private const int RegistrationVersion = 4;
    private static readonly string[] Par1Extensions = Enumerable.Range(1, 99).Select(number => $".p{number:00}").Prepend(".par").ToArray();
    private static readonly string[] Par2Extensions = [".par2"];
    private static readonly Lazy<(string Path, byte[] Bytes)> Helper = new(LoadHelper);
    private static readonly string ExplorerFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), App.DisplayName, "Explorer");
    private static readonly string IconPath = Path.Combine(ExplorerFolder, "PAR Checker.ico");

    private static string Executable => Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unavailable.");

    internal static (ExplorerRegistrationState State, bool CreateCommands) Read()
    {
        using var capabilities = Registry.CurrentUser.OpenSubKey(Capabilities);
        using var associations = Registry.CurrentUser.OpenSubKey(Associations);
        using var classes = Registry.CurrentUser.OpenSubKey(Classes);
        using var createMenu = classes?.OpenSubKey(@"Directory" + CreateVerb);
        using var createFileMenu = classes?.OpenSubKey("*" + CreateVerb);
        using var par1Menu = classes?.OpenSubKey(@"SystemFileAssociations\.par" + OpenVerb);
        using var par2Menu = classes?.OpenSubKey(@"SystemFileAssociations\.par2" + OpenVerb);
        using var volumeMenu = classes?.OpenSubKey(@"SystemFileAssociations\.p01" + OpenVerb);
        bool createCommands = createMenu != null || createFileMenu != null;
        bool par1 = associations?.GetValue(".par") != null;
        bool par2 = associations?.GetValue(".par2") != null;
        string? path = capabilities?.GetValue("Executable") as string;
        if (path == null && !par1 && !par2 && !createCommands && par1Menu == null && par2Menu == null && volumeMenu == null)
            return (ExplorerRegistrationState.Unregistered, false);

        using var server = classes?.OpenSubKey(Server);
        using var native = server?.OpenSubKey("InprocServer32");
        bool current = par1 && par2 && string.Equals(path, Executable, StringComparison.OrdinalIgnoreCase) &&
            Equals(capabilities?.GetValue("RegistrationVersion"), RegistrationVersion) && File.Exists(IconPath) &&
            par1Menu != null && par2Menu != null && volumeMenu != null &&
            (!createCommands || (createMenu != null && createFileMenu != null)) && File.Exists(Helper.Value.Path) &&
            string.Equals(server?.GetValue("Executable") as string, path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(native?.GetValue("") as string, Helper.Value.Path, StringComparison.OrdinalIgnoreCase);
        return (current ? ExplorerRegistrationState.Current : ExplorerRegistrationState.NeedsUpdate, createCommands);
    }

    internal static void Register(bool createCommands) => Configure(true, createCommands);

    internal static void Unregister() => Configure(false, false);

    internal static bool SetCreateCommands(bool enabled)
    {
        using var capabilities = Registry.CurrentUser.OpenSubKey(Capabilities);
        if (capabilities?.GetValue("Executable") is not string path || string.IsNullOrWhiteSpace(path)) return false;
        using var classes = Registry.CurrentUser.CreateSubKey(Classes);
        if (enabled) InstallAsset(IconPath, ReadResource("ParChecker.Explorer.ico"));
        WriteCreateCommands(classes, path, enabled);
        NotifyShell(0x08000000, 0, 0, 0);
        return true;
    }

    private static void Configure(bool registered, bool createCommands)
    {
        string executable = Executable;
        string command = $"\"{executable}\" \"%1\"";
        if (registered) InstallAsset(IconPath, ReadResource("ParChecker.Explorer.ico"));

        using var classes = Registry.CurrentUser.CreateSubKey(Classes);
        using var associations = Registry.CurrentUser.CreateSubKey(Associations);
        using var capabilities = Registry.CurrentUser.CreateSubKey(Capabilities);
        using var apps = Registry.CurrentUser.CreateSubKey(RegisteredApps);
        WriteRecoveryCommands(classes, executable, registered);
        WriteCreateCommands(classes, executable, registered && createCommands);
        RegisterFormat(classes, associations, Par1Extensions, "ParChecker.PAR1", "PAR1 recovery file", command, IconPath, registered);
        RegisterFormat(classes, associations, Par2Extensions, "ParChecker.PAR2", "PAR2 recovery file", command, IconPath, registered);
        apps.DeleteValue(PreviousAppName, false);
        if (registered)
        {
            capabilities.SetValue("ApplicationName", App.DisplayName);
            capabilities.SetValue("ApplicationDescription", "Verify, repair, and create parity recovery sets.");
            capabilities.SetValue("ApplicationIcon", IconPath);
            capabilities.SetValue("Executable", executable);
            capabilities.SetValue("RegistrationVersion", RegistrationVersion, RegistryValueKind.DWord);
            apps.SetValue(App.DisplayName, Capabilities);
        }
        else
        {
            apps.DeleteValue(App.DisplayName, false);
            Registry.CurrentUser.DeleteSubKeyTree(Capabilities, false);
        }

        NotifyShell(0x08000000, 0, 0, 0);
    }

    private static void WriteRecoveryCommands(RegistryKey classes, string executable, bool enabled)
    {
        if (enabled)
        {
            var helper = Helper.Value;
            InstallAsset(helper.Path, helper.Bytes);
            using var server = classes.CreateSubKey(Server);
            server.SetValue("Executable", executable);
            using var inProcess = server.CreateSubKey("InprocServer32");
            inProcess.SetValue("", helper.Path);
            inProcess.SetValue("ThreadingModel", "Apartment");
        }
        else classes.DeleteSubKeyTree(Server, false);

        foreach (string extension in Par1Extensions.Concat(Par2Extensions))
        {
            string path = @"SystemFileAssociations\" + extension;
            classes.DeleteSubKeyTree(path + PreviousVerifyVerb, false);
            SetRecoveryVerb(classes, path + OpenVerb, IconPath, enabled);
        }
    }

    private static void WriteCreateCommands(RegistryKey classes, string executable, bool enabled)
    {
        string create = $"\"{executable}\" --create \"%1\"";
        SetVerb(classes, "*" + CreateVerb, $"Create PAR2 with {App.DisplayName}", create, IconPath, enabled);
        SetVerb(classes, "Directory" + CreateVerb, $"Create PAR2 with {App.DisplayName}", create, IconPath, enabled);
    }

    private static void RegisterFormat(RegistryKey classes, RegistryKey associations, string[] extensions,
        string id, string description, string command, string icon, bool enable)
    {
        if (enable)
        {
            using var format = classes.CreateSubKey(id);
            format.SetValue("", description);
            using var iconKey = format.CreateSubKey("DefaultIcon");
            iconKey.SetValue("", icon);
            using var open = format.CreateSubKey(@"shell\open\command");
            open.SetValue("", command);
        }
        else classes.DeleteSubKeyTree(id, false);

        foreach (string extension in extensions)
        {
            string openWithPath = extension + @"\OpenWithProgids";
            if (enable)
            {
                using var openWith = classes.CreateSubKey(openWithPath);
                openWith.SetValue(id, Array.Empty<byte>(), RegistryValueKind.None);
                associations.SetValue(extension, id);
                string? userChoice = ReadUserChoice(extension);
                if (string.IsNullOrWhiteSpace(userChoice) && CanUseDefault(extension))
                {
                    using var extensionKey = classes.CreateSubKey(extension);
                    extensionKey.SetValue("", id);
                }
                using var currentType = Registry.ClassesRoot.OpenSubKey(extension);
                string? defaultApp = string.IsNullOrWhiteSpace(userChoice) ? currentType?.GetValue("") as string : userChoice;
                if (string.Equals(defaultApp, id, StringComparison.OrdinalIgnoreCase))
                {
                    using var extensionKey = classes.CreateSubKey(extension);
                    using var iconKey = extensionKey.CreateSubKey("DefaultIcon");
                    if (string.IsNullOrWhiteSpace(iconKey.GetValue("") as string)) iconKey.SetValue("", icon);
                }
            }
            else
            {
                using var openWith = classes.OpenSubKey(openWithPath, writable: true);
                openWith?.DeleteValue(id, false);
                associations.DeleteValue(extension, false);
                using var extensionKey = classes.OpenSubKey(extension, writable: true);
                if (string.Equals(extensionKey?.GetValue("") as string, id, StringComparison.OrdinalIgnoreCase))
                    extensionKey?.DeleteValue("", false);
                using var iconKey = extensionKey?.OpenSubKey("DefaultIcon", writable: true);
                if (string.Equals(iconKey?.GetValue("") as string, icon, StringComparison.OrdinalIgnoreCase))
                {
                    iconKey?.DeleteValue("", false);
                    if (iconKey is { ValueCount: 0, SubKeyCount: 0 })
                        extensionKey?.DeleteSubKey("DefaultIcon", false);
                }
            }
        }
    }

    private static string? ReadUserChoice(string extension)
    {
        using var userChoice = Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoice");
        return userChoice?.GetValue("ProgId") as string;
    }

    private static bool CanUseDefault(string extension)
    {
        using var currentType = Registry.ClassesRoot.OpenSubKey(extension);
        string? currentId = currentType?.GetValue("") as string;
        if (string.IsNullOrWhiteSpace(currentId)) return true;
        using var currentFormat = Registry.ClassesRoot.OpenSubKey(currentId);
        if (currentFormat == null) return true;
        using var currentCommand = currentFormat.OpenSubKey(@"shell\open\command");
        if (currentCommand?.GetValue("") is not string command || !command.StartsWith('"')) return false;
        int end = command.IndexOf('"', 1);
        if (end <= 1) return false;
        string executable = Environment.ExpandEnvironmentVariables(command[1..end]);
        return Path.IsPathFullyQualified(executable)
            && Path.GetFileName(executable).Equals("QuickPar.exe", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(executable);
    }

    private static void SetRecoveryVerb(RegistryKey classes, string path, string icon, bool enable)
    {
        if (!enable)
        {
            classes.DeleteSubKeyTree(path, false);
            return;
        }
        using var verb = classes.CreateSubKey(path);
        verb.SetValue("MUIVerb", App.DisplayName);
        verb.SetValue("Icon", icon);
        verb.SetValue("MultiSelectModel", "Player");
        using var command = verb.CreateSubKey("command");
        command.SetValue("", "");
        command.SetValue("DelegateExecute", ClassId);
    }

    private static (string Path, byte[] Bytes) LoadHelper()
    {
        byte[] bytes = ReadResource("ParChecker.Explorer.x64.dll");
        string version = Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 8));
        string path = Path.Combine(ExplorerFolder, $"PAR Checker-{version}.dll");
        return (path, bytes);
    }

    private static byte[] ReadResource(string name)
    {
        using var source = typeof(App).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"The PAR Checker Explorer resource '{name}' is missing.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void InstallAsset(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(ExplorerFolder);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { ArchiveRepairer.RemoveTemporary(temporary); }
    }

    private static void SetVerb(RegistryKey classes, string path, string title, string command, string icon, bool enable)
    {
        if (!enable)
        {
            classes.DeleteSubKeyTree(path, false);
            return;
        }
        using var verb = classes.CreateSubKey(path);
        verb.SetValue("MUIVerb", title);
        verb.SetValue("Icon", icon);
        verb.SetValue("MultiSelectModel", "Single");
        using var action = verb.CreateSubKey("command");
        action.SetValue("", command);
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static partial void NotifyShell(int eventId, uint flags, nint first, nint second);
}

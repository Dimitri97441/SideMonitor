// SideMonitor-Setup - installateur autonome (contient SideMonitor.exe).
// Installe pour l'utilisateur courant, sans droits administrateur.
// Lancé avec /uninstall (depuis Paramètres > Applications), il désinstalle.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SideMonitorSetup
{
    static class Program
    {
        internal const string Version = "1.2.0";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SideMonitor";

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\SideMonitor"); } }
        static string Exe { get { return Path.Combine(Dir, "SideMonitor.exe"); } }
        static string Uninstaller { get { return Path.Combine(Dir, "Desinstaller.exe"); } }
        static string Shortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SideMonitor.lnk"); } }
        static string SettingsDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SideMonitor"); } }

        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool silent = Array.Exists(args, a => a.Equals("/S", StringComparison.OrdinalIgnoreCase));
            try
            {
                if (Array.Exists(args, a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!silent && MessageBox.Show("Désinstaller SideMonitor ?", "SideMonitor",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
                    Uninstall();
                    if (!silent) MessageBox.Show("SideMonitor a été désinstallé.", "SideMonitor",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                if (silent) { Install(true, false); return 0; }
                var f = new SetupForm();
                Application.Run(f);
                if (!f.Accepted) return 1;
                Install(f.Autostart, true);
                MessageBox.Show("SideMonitor " + Version + " est installé.\n\nIl s'affiche sur le bord droit de l'écran. "
                    + "Clic droit sur la barre pour les options.", "SideMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            catch (Exception ex)
            {
                if (!silent) MessageBox.Show("L'opération a échoué :\n\n" + ex.Message, "SideMonitor",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
        }

        static void StopRunning()
        {
            foreach (var p in Process.GetProcessesByName("SideMonitor"))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
            Thread.Sleep(300);
        }

        static void Install(bool autostart, bool launch)
        {
            StopRunning();
            Directory.CreateDirectory(Dir);

            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SideMonitor.exe"))
            using (var o = File.Create(Exe)) s.CopyTo(o);

            // L'installateur se copie lui-même pour servir de désinstallateur.
            string self = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(Uninstaller), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, Uninstaller, true);

            // Raccourci menu Démarrer
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic sh = Activator.CreateInstance(t);
            dynamic lnk = sh.CreateShortcut(Shortcut);
            lnk.TargetPath = Exe; lnk.WorkingDirectory = Dir; lnk.IconLocation = Exe + ",0";
            lnk.Description = "Barre latérale de surveillance système";
            lnk.Save();

            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (autostart) k.SetValue("SideMonitor", "\"" + Exe + "\"");
                else if (k.GetValue("SideMonitor") != null) k.DeleteValue("SideMonitor");
            }

            using (var k = Registry.CurrentUser.CreateSubKey(UninstKey))
            {
                k.SetValue("DisplayName", "SideMonitor");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "SideMonitor");
                k.SetValue("DisplayIcon", Exe);
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Uninstaller + "\" /uninstall");
                k.SetValue("QuietUninstallString", "\"" + Uninstaller + "\" /uninstall /S");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)((new FileInfo(Exe).Length + new FileInfo(Uninstaller).Length) / 1024), RegistryValueKind.DWord);
            }

            // Ancien script de désinstallation (version 1.0/1.1 installée par install.ps1)
            try { File.Delete(Path.Combine(Dir, "desinstaller.cmd")); } catch { }

            if (launch) Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Dir, UseShellExecute = true });
        }

        static void Uninstall()
        {
            StopRunning();
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (k != null && k.GetValue("SideMonitor") != null) k.DeleteValue("SideMonitor");
            Registry.CurrentUser.DeleteSubKeyTree(UninstKey, false);
            try { File.Delete(Shortcut); } catch { }
            try { if (Directory.Exists(SettingsDir)) Directory.Delete(SettingsDir, true); } catch { }
            try { File.Delete(Exe); } catch { }
            // Le désinstallateur ne peut pas s'effacer lui-même : un cmd caché supprime le dossier après sa fermeture.
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + Dir + "\"")
            { CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false,
              WorkingDirectory = Path.GetTempPath() });
        }
    }

    class SetupForm : Form
    {
        public bool Accepted, Autostart = true;

        public SetupForm()
        {
            Text = "Installation de SideMonitor";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(440, 250);
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = "SideMonitor " + Program.Version, Font = new Font("Segoe UI Semibold", 15f),
                Location = new Point(24, 20), AutoSize = true };
            var desc = new Label { Location = new Point(26, 62), Size = new Size(390, 80),
                Text = "Une barre transparente sur le bord droit de l'écran : processeur, mémoire, carte graphique, "
                     + "batterie, disques et réseau.\n\nInstallée pour vous seul, sans droits administrateur et sans pilote." };
            var chk = new CheckBox { Text = "Lancer SideMonitor au démarrage de Windows", Checked = true,
                Location = new Point(28, 150), AutoSize = true };
            var ok = new Button { Text = "Installer", Size = new Size(100, 32), Location = new Point(214, 198) };
            var cancel = new Button { Text = "Annuler", Size = new Size(100, 32), Location = new Point(320, 198),
                DialogResult = DialogResult.Cancel };
            ok.Click += delegate { Accepted = true; Autostart = chk.Checked; Close(); };
            AcceptButton = ok; CancelButton = cancel;
            Controls.AddRange(new Control[] { title, desc, chk, ok, cancel });
        }
    }
}

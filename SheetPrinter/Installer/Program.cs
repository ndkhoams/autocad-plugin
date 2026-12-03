using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CadtoolsInstaller
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            if (!IsRunningAsAdministrator())
            {
                DialogResult result = MessageBox.Show(
                    "Chương trình cần quyền Administrator để cài đặt. Bạn có muốn khởi động lại bằng quyền Administrator không?",
                    "Yêu cầu quyền Administrator",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (result == DialogResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        MessageBox.Show("Không thể khởi động chương trình bằng quyền Administrator.", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }

                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm());
        }

        private static bool IsRunningAsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        internal static void InstallPayload(IProgress<string> progress)
        {
            const string targetDir = @"C:\Autodesk";
            progress.Report("Đang chuẩn bị dữ liệu cài đặt...");

            var assembly = Assembly.GetExecutingAssembly();
            string resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith(".Payload.payload.zip", StringComparison.OrdinalIgnoreCase));

            if (resourceName == null)
                throw new InvalidOperationException("Không tìm thấy payload cài đặt được nhúng trong ứng dụng.");

            string tempZip = Path.Combine(Path.GetTempPath(), "cadtools_payload_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (Stream resource = assembly.GetManifestResourceStream(resourceName))
                {
                    if (resource == null)
                        throw new InvalidOperationException("Không thể đọc payload cài đặt.");

                    using (var output = File.Create(tempZip))
                        resource.CopyTo(output);
                }

                Directory.CreateDirectory(targetDir);
                progress.Report("Đang giải nén CADtools.bundle...");

                string bundleDir = Path.Combine(targetDir, "CADtools.bundle");
                if (Directory.Exists(bundleDir))
                    Directory.Delete(bundleDir, recursive: true);

                ZipFile.ExtractToDirectory(tempZip, targetDir);

                string regPath = Path.Combine(bundleDir, "Install.reg");
                if (!File.Exists(regPath))
                    throw new InvalidOperationException("Không tìm thấy Install.reg trong payload vừa giải nén.");

                progress.Report("Đang đăng ký tiện ích CAD...");
                var startInfo = new ProcessStartInfo
                {
                    FileName = "regedit.exe",
                    Arguments = "/s \"" + regPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (Process process = Process.Start(startInfo))
                {
                    if (process == null)
                        throw new InvalidOperationException("Không thể khởi chạy tiến trình đăng ký tiện ích.");

                    process.WaitForExit();
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException("Đăng ký tiện ích thất bại (mã lỗi " + process.ExitCode + ").");
                }
            }
            finally
            {
                if (File.Exists(tempZip))
                    File.Delete(tempZip);
            }
        }

        internal static void UninstallPayload(IProgress<string> progress)
        {
            string[] registryKeys =
            {
                @"Software\Autodesk\AutoCAD\R23.0\ACAD-2001:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R23.1\ACAD-3001:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R24.0\ACAD-4001:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R24.1\ACAD-5101:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R24.2\ACAD-6101:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R24.3\ACAD-7101:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R25.0\ACAD-8101:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R25.1\ACAD-9101:409\Applications\CADtools",
                @"Software\Autodesk\AutoCAD\R25.2\ACAD-0101:409\Applications\CADtools"
            };

            progress.Report("Đang gỡ đăng ký tiện ích CAD...");
            foreach (string registryKey in registryKeys)
                Registry.CurrentUser.DeleteSubKeyTree(registryKey, throwOnMissingSubKey: false);

            progress.Report("Đang xóa thư mục CADtools.bundle...");
            string bundleDir = @"C:\Autodesk\CADtools.bundle";
            if (Directory.Exists(bundleDir))
                Directory.Delete(bundleDir, recursive: true);
        }
    }

    internal sealed class InstallerForm : Form
    {
        private readonly Label statusLabel;
        private readonly ProgressBar progressBar;
        private readonly Button installButton;
        private readonly Button readmeButton;
        private readonly Button uninstallButton;
        private readonly Button closeButton;

        public InstallerForm()
        {
            Text = "AutoCad Sheet Printer Installer";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            ClientSize = new Size(620, 410);
            BackColor = Color.FromArgb(244, 247, 251);
            Font = new Font("Segoe UI", 9F);

            var header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 135,
                BackColor = Color.FromArgb(27, 54, 93)
            };

            var badge = new Label
            {
                Text = "A",
                Location = new Point(34, 36),
                Size = new Size(54, 54),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 24F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(48, 125, 218)
            };
            header.Controls.Add(badge);
            header.Controls.Add(new Label
            {
                Text = "AutoCad Tools Installer",
                Location = new Point(105, 35),
                AutoSize = true,
                Font = new Font("Segoe UI", 19F, FontStyle.Bold),
                ForeColor = Color.White
            });
            header.Controls.Add(new Label
            {
                Text = "Sheet Set Manager and Printer",
                Location = new Point(107, 76),
                AutoSize = true,
                Font = new Font("Segoe UI", 10F),
                ForeColor = Color.FromArgb(207, 220, 238)
            });
            Controls.Add(header);

            var infoCard = new Panel
            {
                Location = new Point(30, 160),
                Size = new Size(560, 145),
                BackColor = Color.White
            };
            infoCard.Controls.Add(new Label
            {
                Text = "Cài đặt tiện ích",
                Location = new Point(22, 18),
                AutoSize = true,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 52, 70)
            });
           

            statusLabel = new Label
            {
                Text = "Sẵn sàng cài đặt. Nhấn nút bên dưới để bắt đầu.",
                Location = new Point(23, 82),
                Size = new Size(510, 22),
                AutoEllipsis = true,
                ForeColor = Color.FromArgb(52, 71, 98)
            };
            infoCard.Controls.Add(statusLabel);

            progressBar = new ProgressBar
            {
                Location = new Point(23, 112),
                Size = new Size(510, 12),
                Style = ProgressBarStyle.Continuous,
                Value = 0
            };
            infoCard.Controls.Add(progressBar);
            Controls.Add(infoCard);

            installButton = new Button
            {
                Text = "Cài đặt",
                Location = new Point(344, 333),
                Size = new Size(125, 42),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(42, 112, 202),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            installButton.FlatAppearance.BorderSize = 0;
            installButton.Click += InstallButton_Click;
            Controls.Add(installButton);

            readmeButton = new Button
            {
                Text = "Xem Readme",
                Location = new Point(344, 333),
                Size = new Size(125, 42),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(58, 72, 91),
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand,
                Visible = false
            };
            readmeButton.FlatAppearance.BorderColor = Color.FromArgb(213, 220, 230);
            readmeButton.Click += ReadmeButton_Click;
            Controls.Add(readmeButton);

            uninstallButton = new Button
            {
                Text = "Gỡ cài đặt",
                Location = new Point(209, 333),
                Size = new Size(125, 42),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(58, 72, 91),
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand,
                Visible = Directory.Exists(@"C:\Autodesk\CADtools.bundle")
            };
            uninstallButton.FlatAppearance.BorderColor = Color.FromArgb(213, 220, 230);
            uninstallButton.Click += UninstallButton_Click;
            Controls.Add(uninstallButton);

            closeButton = new Button
            {
                Text = "Thoát",
                Location = new Point(479, 333),
                Size = new Size(111, 42),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(58, 72, 91),
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand
            };
            closeButton.FlatAppearance.BorderColor = Color.FromArgb(213, 220, 230);
            closeButton.Click += (sender, args) => Close();
            Controls.Add(closeButton);
        }

        private async void InstallButton_Click(object sender, EventArgs e)
        {
            installButton.Enabled = false;
            uninstallButton.Enabled = false;
            closeButton.Enabled = false;
            readmeButton.Enabled = false;
            progressBar.Style = ProgressBarStyle.Marquee;
            progressBar.MarqueeAnimationSpeed = 24;

            try
            {
                var progress = new Progress<string>(message => statusLabel.Text = message);
                await Task.Run(() => Program.InstallPayload(progress));

                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = 100;
                statusLabel.Text = "Cài đặt thành công! CADtools đã sẵn sàng sử dụng.";
                statusLabel.ForeColor = Color.FromArgb(30, 132, 82);
                installButton.Visible = false;
                closeButton.Text = "Đóng";
                closeButton.Enabled = true;
                readmeButton.Visible = true;
                readmeButton.Enabled = true;
                uninstallButton.Visible = true;
                uninstallButton.Enabled = true;
            }
            catch (Exception ex)
            {
                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = 0;
                statusLabel.Text = "Cài đặt thất bại: " + ex.Message;
                statusLabel.ForeColor = Color.FromArgb(185, 55, 55);
                statusLabel.AutoEllipsis = false;
                installButton.Text = "Thử lại";
                installButton.Enabled = true;
                uninstallButton.Enabled = true;
                closeButton.Enabled = true;
                readmeButton.Enabled = true;
            }
        }

        private async void UninstallButton_Click(object sender, EventArgs e)
        {
            DialogResult result = MessageBox.Show(
                "Bạn có chắc chắn muốn gỡ CADtools và xóa các đăng ký AutoCAD liên quan không?",
                "Xác nhận gỡ cài đặt",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (result != DialogResult.Yes)
                return;

            installButton.Enabled = false;
            uninstallButton.Enabled = false;
            readmeButton.Enabled = false;
            closeButton.Enabled = false;
            progressBar.Style = ProgressBarStyle.Marquee;
            progressBar.MarqueeAnimationSpeed = 24;

            try
            {
                var progress = new Progress<string>(message => statusLabel.Text = message);
                await Task.Run(() => Program.UninstallPayload(progress));

                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = 100;
                statusLabel.Text = "CADtools đã được gỡ cài đặt thành công.";
                statusLabel.ForeColor = Color.FromArgb(30, 132, 82);
                uninstallButton.Visible = false;
                readmeButton.Visible = false;
                installButton.Text = "Cài đặt";
                installButton.Visible = true;
                installButton.Enabled = true;
                closeButton.Enabled = true;
            }
            catch (Exception ex)
            {
                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = 0;
                statusLabel.Text = "Gỡ cài đặt thất bại: " + ex.Message;
                statusLabel.ForeColor = Color.FromArgb(185, 55, 55);
                statusLabel.AutoEllipsis = false;
                installButton.Enabled = true;
                uninstallButton.Enabled = true;
                readmeButton.Enabled = true;
                closeButton.Enabled = true;
            }
        }

        private void ReadmeButton_Click(object sender, EventArgs e)
        {
            string readmePath = @"C:\Autodesk\CADtools.bundle\readme.pdf";
            if (!File.Exists(readmePath))
            {
                MessageBox.Show("Không tìm thấy tệp Readme tại: " + readmePath, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = readmePath,
                UseShellExecute = true
            });
        }
    }
}
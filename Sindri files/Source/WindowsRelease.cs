using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;

internal sealed partial class SindriWindow
{
    private string portableFolder;
    private bool checkingRelease;

    private async void CheckPortableUpdate()
    {
        if (checkingRelease) return;
        checkingRelease = true;
        status.Text = "Checking for Sindri updates...";
        try
        {
            string folder = await Task.Run(() => WindowsRelease.Download(installationFolder));
            if (IsDisposed || closingCheckpoint || endingWorkspace) return;
            if (folder == null)
            {
                SindriNotice.ShowMessage(this, "Sindri Update", "You have the latest Windows build.");
                return;
            }
            if (bulkRunning || exportingImage || recoveryDisabled)
            {
                ShowError("Wait for the current operation to finish, then click Update again.");
                return;
            }
            portableFolder = folder;
            SindriNotice.ShowMessage(this, "Sindri Update",
                "Sindri will reopen your workspace in the new version. Next time, run Sindri.exe from this folder:\r\n" + folder);
            updatingApplication = true;
            Close();
        }
        catch (Exception ex)
        {
            if (!IsDisposed) ShowError("Could not update Sindri. Your current copy is unchanged.\r\n" + ex.Message);
        }
        finally
        {
            checkingRelease = false;
            if (!IsDisposed) status.Text = "";
        }
    }

    internal static ProcessStartInfo PortableRestart(string folder, string workspace)
    {
        var start = new ProcessStartInfo(Path.Combine(folder, "Sindri.exe"))
        {
            UseShellExecute = false, WorkingDirectory = folder
        };
        start.EnvironmentVariables.Remove("SINDRI_OPEN_IMAGE");
        start.EnvironmentVariables[UpdateWorkspaceVariable] = Path.GetFileName(workspace);
        return start;
    }
}

internal static class WindowsRelease
{
    private const string Releases = "https://github.com/HighExistentialHeretic/Sindri-Windows/releases/";
    private const string Package = "Sindri-develop-win-x64.zip";

    internal static string Download(string current)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        using (var client = new WebClient())
        {
            client.Headers[HttpRequestHeader.UserAgent] = "Sindri-Windows";
            string[] info = client.DownloadString(Releases + "latest/download/Sindri-version.txt").Trim().Split(' ');
            long build;
            if (info.Length != 2 || !long.TryParse(info[0], out build) || build < 1 || info[1].Length != 64)
                throw new InvalidDataException("Invalid Windows release information.");
            if (build <= SindriBuild.Number) return null;
            var parent = new DirectoryInfo(current).Parent;
            if (parent != null && new DirectoryInfo(current).Name == "Sindri files" &&
                File.Exists(Path.Combine(parent.FullName, "Compile and Run.cmd")))
                parent = parent.Parent;
            if (parent == null) throw new IOException("Extract Sindri into its own folder before updating.");
            string zip = Path.Combine(parent.FullName, Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                client.DownloadFile(Releases + "download/build-" + build + "/" + Package, zip);
                return Install(zip, info[1], Path.Combine(parent.FullName, "Sindri-" + build));
            }
            finally { File.Delete(zip); }
        }
    }

    internal static string Install(string zip, string digest, string destination)
    {
        using (var stream = File.OpenRead(zip))
        using (var sha = SHA256.Create())
        {
            if (!string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""), digest,
                StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The update checksum did not match.");
            stream.Position = 0;
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (string required in new[] { "Sindri.exe", "Sindri.ico", "webp/cwebp.exe",
                    "webp/dwebp.exe", "native/opencv/OpenCvSharpExtern.dll", "fonts/Lato/Lato-Regular.ttf" })
                    if (archive.GetEntry(required) == null) throw new InvalidDataException("Incomplete Sindri update.");
                string stage = destination + "-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(stage);
                try
                {
                    archive.ExtractToDirectory(stage);
                    if (Directory.Exists(destination)) destination += "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    Directory.Move(stage, destination);
                    return destination;
                }
                finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            }
        }
    }
}

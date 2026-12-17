using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Renci.SshNet;
using WalletVault;

internal static class RecoveryAuditChecks
{
    internal static async Task Run(string[] args)
    {
        string root = Path.GetFullPath(args[1]);
        var input = JsonNode.Parse(File.ReadAllBytes(Path.Combine(root, "recovery-input.test.json")))!;
        if (input["synthetic_only"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("Synthetic fixture required");
        string password = input["password"]!.GetValue<string>();
        int checks = 0;
        void Check(bool ok, string text)
        {
            if (!ok)
                throw new Exception(text);
            checks++;
            Console.WriteLine("PASS " + text);
        }
        SftpConnectionSettings Settings(string name) => new()
        {
            Host = "127.0.0.1",
            Port = 48327,
            User = Environment.UserName,
            Fingerprint = args[2],
            PrivateKey = File.ReadAllText(args[3]),
            Directory = Path.Combine(root, name)
        };
        using var direct = new SftpClient(new ConnectionInfo("127.0.0.1", 48327, Environment.UserName, new PrivateKeyAuthenticationMethod(Environment.UserName, new PrivateKeyFile(args[3]))));
        direct.HostKeyReceived += (_, e) => e.CanTrust = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=') == args[2];
        direct.Connect();
        async Task<JsonObject> Core(SftpProfileSession session, JsonObject request)
        {
            request["root"] = session.MemoryRoot;
            using var operation = await session.AcquireProfileAsync();
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "walletvault-cli.exe"), "--memory-manual") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var diagnostics = process.StandardError.ReadToEndAsync();
            await process.StandardOutput.ReadLineAsync();
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                request,
                memory_profile = session.Snapshot()
            }));
            await process.StandardInput.FlushAsync();
            JsonObject? result = null;
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var item = JsonNode.Parse(line)!.AsObject();
                if (item["event"]?.GetValue<string>() == "profile_checkpoint")
                {
                    await session.CommitAsync(item["profile"]!.AsObject());
                    await process.StandardInput.WriteLineAsync("profile_saved");
                    await process.StandardInput.FlushAsync();
                }
                else if (item["ok"]?.GetValue<bool>() == true)
                    result = item;
                else if (item["ok"]?.GetValue<bool>() == false)
                    throw new InvalidOperationException("Synthetic core audit request failed: " + item["error"]?.GetValue<string>());
                else
                    throw new InvalidOperationException("Unexpected phone interaction in archive export / empty-profile rotation test.");
            }
            await process.WaitForExitAsync();
            await diagnostics;
            return result ?? throw new InvalidOperationException("Missing core result");
        }
        SftpProfileSession.BootstrapPath = Path.Combine(root, "source-bootstrap.json");
        var settings = Settings("source-server");
        Directory.CreateDirectory(settings.Directory);
        string archive = Path.Combine(root, "sftp-export-full.wvbackup");
        using (var source = await SftpProfileSession.CreateAsync(settings, password, File.ReadAllBytes(Path.Combine(root, "source-profile.test.json"))))
        {
            await Core(source, new()
            {
                ["action"] = "storage_password_check",
                ["password"] = password
            });
            var result = await Core(source, new()
            {
                ["action"] = "backup_full",
                ["password"] = password,
                ["output"] = archive
            });
            Check(File.Exists(archive), "real core creates a full archive from the RAM-only SFTP profile");
            Check(!Directory.Exists(source.MemoryRoot), "full SFTP export does not materialize a working profile on disk");
            Check(!direct.ListDirectory(settings.Directory).Any(f => f.Name.EndsWith(".wvbackup")), "current application export writes locally, not automatically to SFTP");
            direct.CreateDirectory(settings.Directory + "/recovery");
            direct.WriteAllBytes(settings.Directory + "/recovery/full.wvbackup", File.ReadAllBytes(archive));
            byte[] downloaded = direct.ReadAllBytes(settings.Directory + "/recovery/full.wvbackup");
            File.WriteAllBytes(Path.Combine(root, "downloaded-full.wvbackup"), downloaded);
            Check(CryptographicOperations.FixedTimeEquals(SHA256.HashData(downloaded), SHA256.HashData(File.ReadAllBytes(archive))), "manually uploaded portable archive downloads byte-identically from SFTP");
        }
        byte[] head = direct.ReadAllBytes(settings.Directory + "/current.wvs");
        File.Move(SftpProfileSession.BootstrapPath, Path.Combine(root, "lost-pc-bootstrap.test.json"));
        bool noBootstrap = false;
        try
        {
            using var denied = await SftpProfileSession.OpenAsync(password);
        }
        catch (FileNotFoundException) { noBootstrap = true; }
        Check(noBootstrap, "fresh PC cannot open current SFTP profile without its old local bootstrap");
        bool existing = false;
        try
        {
            using var denied = await SftpProfileSession.CreateAsync(Settings("source-server"), password, Encoding.UTF8.GetBytes("{\"files\":{}}"));
        }
        catch (IOException) { existing = true; }
        Check(existing && head.SequenceEqual(direct.ReadAllBytes(settings.Directory + "/current.wvs")), "fresh setup refuses the existing SFTP profile and preserves its head");
        SftpProfileSession.BootstrapPath = Path.Combine(root, "rotation-bootstrap.json");
        var rotation = Settings("rotation-server");
        Directory.CreateDirectory(rotation.Directory);
        const string changed = "Synthetic changed recovery-audit PC password!", interrupted = "Synthetic interrupted recovery-audit PC password!";
        using (var active = await SftpProfileSession.CreateAsync(rotation, password, Encoding.UTF8.GetBytes("{\"files\":{}}")))
        {
            await Core(active, new()
            {
                ["action"] = "set_pc_password",
                ["password"] = password
            });
            await active.PreparePasswordChangeAsync(password, changed);
            await Core(active, new()
            {
                ["action"] = "change_vault_password",
                ["old_password"] = password,
                ["new_password"] = changed
            });
            active.FinishPasswordChange();
            await Core(active, new()
            {
                ["action"] = "storage_password_check",
                ["password"] = changed
            });
            bool wrong = false;
            try
            {
                await active.VerifyPasswordAsync(password);
            }
            catch (CryptographicException) { wrong = true; }
            Check(wrong, "real core and SFTP envelope both require the new PC password");
            await active.PreparePasswordChangeAsync(changed, interrupted);
            await Core(active, new()
            {
                ["action"] = "change_vault_password",
                ["old_password"] = changed,
                ["new_password"] = interrupted
            });
            active.AbortPasswordChange();
            Check(!active.Connected && File.Exists(SftpProfileSession.PendingPasswordPath), "interrupted committed rotation preserves encrypted recovery configuration");
        }
        using (var recovered = await SftpProfileSession.OpenAsync(interrupted, pendingPassword: true))
        {
            await Core(recovered, new()
            {
                ["action"] = "storage_password_check",
                ["password"] = interrupted
            });
            recovered.PromotePasswordRecovery();
            Check(recovered.Connected, "new password recovers the interrupted SFTP rotation");
        }
        File.WriteAllText(Path.Combine(root, "sftp-result.json"), JsonSerializer.Serialize(new
        {
            checks,
            failed = 0,
            full_archive_source = "real Rust memory backend with synthetic TPM records",
            automatic_full_archive_upload_implemented = false,
            fresh_pc_profile_adoption_implemented = false,
            manual_sftp_archive_roundtrip = true,
            pc_password_rotation_scope = "real credential + SFTP keys, empty financial profile; phone approval covered separately",
            real_funds = false
        }));
    }
}

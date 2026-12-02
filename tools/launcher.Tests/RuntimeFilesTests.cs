using System.IO;
using System.Security.Cryptography;
using System.Text;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The runtime-file row: release-manifest.json first, then SHA256SUMS.txt, else
/// "unverified". Every file here is written by the test, so nothing is taken
/// from a release or from a game (docs/asset-policy.md).
/// </summary>
public class RuntimeFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-runtimefiles-" + Guid.NewGuid().ToString("n"));

    public RuntimeFilesTests()
    {
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void Write(string relative, string content)
    {
        var full = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    private static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    [Fact]
    public void No_manifest_and_no_sums_is_unverified()
    {
        Write("redhex.exe", "not a real executable");
        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Unverified, state);
        Assert.Contains("release-manifest.json", detail);
    }

    [Fact]
    public void A_manifest_entry_outside_the_folder_is_refused()
    {
        Write("redhex.exe", "runtime bytes");
        Write("release-manifest.json", $$"""
            { "files": [ { "path": "../outside.dll", "sha256": "{{Hash("x")}}" } ] }
            """);
        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "");
        Assert.Equal(RuntimeFilesState.Mismatch, state);
        Assert.Contains("outside", detail);
        Assert.Null(ReleaseManifest.PathInside(_root, "../x"));
        Assert.Null(ReleaseManifest.PathInside(_root, "C:/x"));
        Assert.NotNull(ReleaseManifest.PathInside(_root, "D3D12/D3D12Core.dll"));
    }

    [Fact]
    public void A_missing_runtime_exe_is_reported_as_missing()
    {
        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "");
        Assert.Equal(RuntimeFilesState.Missing, state);
        Assert.Contains("redhex.exe", detail);
    }

    [Fact]
    public void A_matching_release_manifest_verifies_every_listed_file()
    {
        Write("redhex.exe", "runtime bytes");
        Write("D3D12/D3D12Core.dll", "agility bytes");
        Write("release-manifest.json", $$"""
            {
              "format": "redhex-release-manifest",
              "files": [
                { "path": "redhex.exe", "sha256": "{{Hash("runtime bytes")}}" },
                { "path": "D3D12/D3D12Core.dll", "sha256": "{{Hash("agility bytes")}}" }
              ]
            }
            """);

        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, Hash("runtime bytes"));
        Assert.Equal(RuntimeFilesState.Verified, state);
        Assert.Contains("2 file(s)", detail);
    }

    [Fact]
    public void A_changed_file_is_a_mismatch_naming_the_file()
    {
        Write("redhex.exe", "runtime bytes");
        Write("release-manifest.json", $$"""
            { "files": [ { "path": "redhex.exe", "sha256": "{{Hash("something else")}}" } ] }
            """);

        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Mismatch, state);
        Assert.Contains("redhex.exe", detail);
    }

    [Fact]
    public void A_file_the_manifest_lists_but_is_absent_is_missing()
    {
        Write("redhex.exe", "runtime bytes");
        Write("release-manifest.json", $$"""
            { "files": [
                { "path": "redhex.exe", "sha256": "{{Hash("runtime bytes")}}" },
                { "path": "fidelityfx/amd_fidelityfx_upscaler_dx12.dll", "sha256": "{{Hash("gone")}}" }
            ] }
            """);

        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Missing, state);
        Assert.Contains("amd_fidelityfx_upscaler_dx12.dll", detail);
    }

    [Fact]
    public void A_manifest_without_hashes_is_unverified_not_a_pass()
    {
        Write("redhex.exe", "runtime bytes");
        Write("release-manifest.json", """{ "files": [ { "path": "redhex.exe" } ] }""");

        var (state, _) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Unverified, state);
    }

    [Fact]
    public void A_broken_manifest_degrades_to_unverified_instead_of_throwing()
    {
        Write("redhex.exe", "runtime bytes");
        Write("release-manifest.json", "{ this is not json");

        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Unverified, state);
        Assert.Contains("unreadable", detail);
    }

    [Fact]
    public void Sha256sums_is_used_when_no_manifest_exists()
    {
        Write("redhex.exe", "runtime bytes");
        Write("SHA256SUMS.txt", $"{Hash("runtime bytes")}  redhex.exe\n");

        var (state, detail) = Preflight.VerifyRuntimeFiles(_root, Hash("runtime bytes"));
        Assert.Equal(RuntimeFilesState.Verified, state);
        Assert.Contains("SHA256SUMS.txt", detail);
    }

    [Fact]
    public void A_sums_file_that_names_nothing_present_is_unverified()
    {
        Write("redhex.exe", "runtime bytes");
        Write("SHA256SUMS.txt", "# no entries for this folder\n");

        var (state, _) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Unverified, state);
    }

    [Fact]
    public void The_manifest_wins_over_the_sums_file()
    {
        Write("redhex.exe", "runtime bytes");
        Write("SHA256SUMS.txt", $"{Hash("other")}  redhex.exe\n");
        Write("release-manifest.json", $$"""
            { "files": [ { "path": "redhex.exe", "sha256": "{{Hash("runtime bytes")}}" } ] }
            """);

        var (state, _) = Preflight.VerifyRuntimeFiles(_root, "hash");
        Assert.Equal(RuntimeFilesState.Verified, state);
    }

    [Fact]
    public void An_unreadable_file_hashes_to_empty_rather_than_throwing()
    {
        Assert.Equal("", Preflight.Sha256File(Path.Combine(_root, "does-not-exist.bin")));
    }
}

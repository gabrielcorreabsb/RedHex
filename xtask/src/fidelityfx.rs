//! The AMD FidelityFX pin (`release/fidelityfx.lock.json`).
//!
//! `scripts/fetch-fidelityfx.ps1` downloads the three DX12 DLLs the runtime
//! loads, and the launcher will call that script; both read this one file as
//! their source of truth, so a slip here would ship a different binary than
//! the one that was smoke-tested. These tests hold the pin to what the runtime
//! actually asks for, and to the shape the script relies on.

#[cfg(test)]
mod tests {
    use std::collections::BTreeSet;

    /// The module whose loader picks the PC upscaler (`const DLL`), and the
    /// frame generation proxy's.
    const HLE_MODULE: &str = include_str!("../../crates/redhex-hle/src/modules/fidelityfx.rs");
    const FRAMEGEN: &str = include_str!("../../crates/redhex-gpu/src/framegen.rs");
    const LOCK: &str = include_str!("../../release/fidelityfx.lock.json");

    fn hex64(value: &str) -> bool {
        value.len() == 64
            && value
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
    }

    /// The value after `"key":` in this file's flat objects: a quoted string,
    /// or bare digits. Enough of JSON to read the same text the script's
    /// `ConvertFrom-Json` does, without a second parser in the workspace.
    fn field<'a>(text: &'a str, key: &str) -> &'a str {
        let needle = format!("\"{key}\"");
        let at = text
            .find(&needle)
            .unwrap_or_else(|| panic!("the pin has no {needle}"));
        let rest = text[at + needle.len()..].trim_start();
        let rest = rest
            .strip_prefix(':')
            .unwrap_or_else(|| panic!("no value after {needle}"))
            .trim_start();
        if let Some(quoted) = rest.strip_prefix('"') {
            let close = quoted.find('"').expect("the value is a closed string");
            return &quoted[..close];
        }
        let digits = rest.bytes().take_while(|b| b.is_ascii_digit()).count();
        assert!(digits > 0, "no value after {needle}");
        &rest[..digits]
    }

    /// One object of the `files` array, by the `name` it gives.
    fn file_object<'a>(text: &'a str, name: &str) -> &'a str {
        let at = text
            .find(&format!("\"{name}\""))
            .unwrap_or_else(|| panic!("the pin has no entry for {name}"));
        let start = text[..at].rfind('{').expect("each entry is an object");
        let end = start + text[start..].find('}').expect("each entry is closed");
        &text[start..=end]
    }

    #[test]
    fn the_sdk_comes_from_the_official_amd_organisation() {
        let url = field(LOCK, "source_url");
        let rest = url
            .strip_prefix("https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/")
            .unwrap_or_else(|| panic!("not an https archive of the official repo: {url}"));
        assert!(!rest.is_empty(), "no archive path in {url}");
        assert!(
            hex64(field(LOCK, "source_sha256")),
            "the archive needs a pinned SHA-256"
        );
        assert!(
            LOCK.contains("\"expected_signer\""),
            "the pin must name the signer"
        );
        let signer = field(LOCK, "expected_signer");
        assert!(
            signer.contains("Advanced Micro Devices"),
            "the signer to require is AMD's, not {signer}"
        );
    }

    /// The three names are the runtime's own: two constants plus the loader
    /// the SDK resolves them through, which the module names in its exports.
    #[test]
    fn the_pinned_dlls_are_the_ones_the_runtime_loads() {
        let pinned: BTreeSet<&str> = LOCK
            .split("\"name\"")
            .skip(1)
            .map(|rest| {
                let open = rest.find('"').expect("a quoted value") + 1;
                let close = open + rest[open..].find('"').expect("the value is quoted");
                &rest[open..close]
            })
            .collect();
        let expected: BTreeSet<&str> = [
            "amd_fidelityfx_loader_dx12.dll",
            "amd_fidelityfx_upscaler_dx12.dll",
            "amd_fidelityfx_framegeneration_dx12.dll",
        ]
        .into_iter()
        .collect();
        assert_eq!(
            pinned, expected,
            "the pin and the runtime disagree on file names"
        );
        for name in &expected {
            assert!(
                LOCK.contains(&format!("\"{name}\"")),
                "{name} is not pinned"
            );
        }
        // What the code says it loads, so the pin cannot drift from it.
        assert!(HLE_MODULE.contains("const DLL: &str = \"amd_fidelityfx_upscaler_dx12.dll\";"));
        assert!(
            FRAMEGEN.contains("const DLL: &str = \"amd_fidelityfx_framegeneration_dx12.dll\";")
        );
        assert!(HLE_MODULE.contains("amd_fidelityfx_loader_xbox.dll"));
    }

    #[test]
    fn every_file_has_a_sha256_and_a_size() {
        for name in [
            "amd_fidelityfx_loader_dx12.dll",
            "amd_fidelityfx_upscaler_dx12.dll",
            "amd_fidelityfx_framegeneration_dx12.dll",
        ] {
            let object = file_object(LOCK, name);
            let sha = field(object, "sha256");
            assert!(
                hex64(sha),
                "{name}: {sha} is not a 64-digit lowercase SHA-256"
            );
            let size = field(object, "size");
            let bytes: u64 = size
                .parse()
                .unwrap_or_else(|_| panic!("{name}: bad size {size}"));
            assert!(bytes > 0, "{name}: size is zero");
            // Every DLL lives under signedbin and nowhere else.
            let path = field(object, "archive_path");
            assert!(
                path.starts_with("Kits/FidelityFX/signedbin/") && path.ends_with(name),
                "{name}: archived at {path}"
            );
        }
    }

    /// The script reads `license.dest_name` and `license.sha256`.
    #[test]
    fn the_licence_is_pinned_too() {
        let at = LOCK
            .find("\"license\"")
            .expect("the pin has a licence entry");
        let object = &LOCK[at..];
        let sha = field(object, "sha256");
        assert!(hex64(sha), "the licence needs a pinned SHA-256, got {sha}");
        assert_eq!(field(object, "dest_name"), "LICENSE-FidelityFX.txt");
        assert_eq!(
            field(object, "archive_path"),
            "Kits/FidelityFX/docs/license.md"
        );
    }

    /// The tag the script downloads, and the commit it resolves to, stay a
    /// pair: the archive URL is built from the tag.
    #[test]
    fn the_tag_and_the_commit_agree() {
        let tag = field(LOCK, "sdk_tag");
        assert!(
            tag.starts_with('v'),
            "the tag looks like v<version>, got {tag}"
        );
        let commit = field(LOCK, "sdk_commit");
        assert_eq!(commit.len(), 40, "the commit is a full SHA-1: {commit}");
        assert!(
            LOCK.contains(&format!("/refs/tags/{tag}.zip")),
            "the URL is not for {tag}"
        );
    }
}

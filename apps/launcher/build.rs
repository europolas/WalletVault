use std::{
    path::{Path, PathBuf},
    process::Command,
};
fn main() {
    println!("cargo:rerun-if-changed=../windows/Assets/WalletVault.ico");
    println!("cargo:rerun-if-changed=../windows/app.manifest");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") {
        return;
    }
    let root = PathBuf::from(std::env::var_os("CARGO_MANIFEST_DIR").unwrap());
    let out = PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    let quote = |p: &Path| {
        p.to_str()
            .expect("Resource path must be Unicode")
            .replace('\\', "\\\\")
    };
    let version = std::env::var("CARGO_PKG_VERSION").unwrap();
    let mut numbers: Vec<u16> = version
        .split('-')
        .next()
        .unwrap()
        .split('.')
        .map(|part| {
            part.parse()
                .expect("Launcher version components must fit Windows VERSIONINFO")
        })
        .collect();
    assert_eq!(
        numbers.len(),
        3,
        "Launcher version must contain major.minor.patch"
    );
    numbers.push(0);
    let numeric_version = numbers
        .iter()
        .map(u16::to_string)
        .collect::<Vec<_>>()
        .join(",");
    let file_version = numbers
        .iter()
        .map(u16::to_string)
        .collect::<Vec<_>>()
        .join(".");
    let rc = out.join("WalletVault.rc");
    let res = out.join("WalletVault.res");
    std::fs::write(
        &rc,
        format!(
            r#"1 ICON "{}"
1 24 "{}"
1 VERSIONINFO
FILEVERSION {numeric_version}
PRODUCTVERSION {numeric_version}
FILEOS 0x40004L
FILETYPE 0x1L
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "040904b0"
  BEGIN
   VALUE "FileVersion", "{file_version}\0"
   VALUE "FileDescription", "WalletVault launcher\0"
   VALUE "ProductName", "WalletVault\0"
   VALUE "ProductVersion", "{}\0"
   VALUE "OriginalFilename", "WalletVault.exe\0"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x409, 1200
 END
END
"#,
            quote(&root.join("../windows/Assets/WalletVault.ico")),
            quote(&root.join("../windows/app.manifest")),
            version
        ),
    )
    .unwrap();
    let mut compilers = vec![PathBuf::from("rc.exe")];
    if let Some(path) = std::env::var_os("ProgramFiles(x86)") {
        let sdk = PathBuf::from(path).join("Windows Kits/10/bin");
        if let Ok(entries) = std::fs::read_dir(sdk) {
            let mut dirs: Vec<_> = entries.flatten().map(|e| e.path()).collect();
            dirs.sort();
            dirs.reverse();
            compilers.extend(dirs.into_iter().map(|p| p.join("x64/rc.exe")));
        }
    }
    let built = compilers.iter().any(|tool| {
        Command::new(tool)
            .arg("/nologo")
            .arg(format!("/fo{}", res.display()))
            .arg(&rc)
            .status()
            .is_ok_and(|s| s.success())
    });
    assert!(
        built,
        "Windows SDK resource compiler is required for the launcher icon/manifest"
    );
    println!("cargo:rustc-link-arg={}", res.display());
}

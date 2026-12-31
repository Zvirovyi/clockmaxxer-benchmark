//! Moves files to where the user can get them back.
use std::io::{Error, ErrorKind, Result};
use std::path::PathBuf;
use std::process::{Command, Stdio};

/// How files are removed. Tests use something else than the trash of the user.
pub type Remover = fn(&[PathBuf]) -> Result<()>;

/// To the trash of the desktop. On a system without one that is known here, the files are deleted.
pub fn to_trash(files: &[PathBuf]) -> Result<()> {
    // A command line has a limited length, and a run can have thousands of files.
    for some in files.chunks(500) {
        match move_to_trash(some) {
            Err(e) if e.kind() == ErrorKind::NotFound => delete(some)?,
            other => other?,
        }
    }
    Ok(())
}
pub fn delete(files: &[PathBuf]) -> Result<()> {
    files.iter().try_for_each(|f| match std::fs::remove_file(f) {
        Err(e) if e.kind() != ErrorKind::NotFound => Err(e),
        _ => Ok(()),
    })
}

/// NotFound = there is no such program.
#[cfg(not(windows))]
fn move_to_trash(files: &[PathBuf]) -> Result<()> {
    let o = Command::new("gio").args(["trash", "--"]).args(files).stdin(Stdio::null()).output()?;
    if o.status.success() {
        return Ok(());
    }
    eprintln!("{}", String::from_utf8_lossy(&o.stderr).trim()); // one line for each file, too much for the window
    Err(Error::other("the trash did not take its files"))
}
#[cfg(windows)]
fn move_to_trash(files: &[PathBuf]) -> Result<()> {
    use std::io::Write;
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    // The names come through the input, so that nothing in them is read as a command.
    let script = "$ErrorActionPreference = 'Stop'; Add-Type -AssemblyName Microsoft.VisualBasic; \
                  [Console]::InputEncoding = [Text.Encoding]::UTF8; \
                  while ($f = [Console]::In.ReadLine()) { \
                  [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($f, 'OnlyErrorDialogs', 'SendToRecycleBin') }";
    let mut child = Command::new("powershell")
        .args(["-NoProfile", "-NonInteractive", "-Command", script])
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::piped())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let mut input = child.stdin.take().expect("piped");
    for f in files {
        writeln!(input, "{}", f.display())?;
    }
    drop(input);
    if child.wait()?.success() { Ok(()) } else { Err(Error::other("the recycle bin did not take them")) }
}

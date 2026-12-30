//! Rule #1, enforced at runtime: game-derived data never lands in the repo.
//!
//! Everything larp produces from the user's files (converted assets,
//! prepared images, shader caches, crash dumps) is as much "from the game"
//! as the files themselves. Every tool that writes such output must call
//! [`ensure_outside_repo`] on the destination first.

use std::path::{Component, Path, PathBuf};

/// Marker file at the root of the source tree.
pub const ROOT_MARKER: &str = ".larp-root";

/// The source tree this binary was compiled from.
#[cfg(not(feature = "chaser-portable"))]
fn compiled_workspace_root() -> PathBuf {
    // crates/larp-core -> workspace root
    Path::new(env!("CARGO_MANIFEST_DIR")).join("..").join("..")
}

#[derive(Debug, thiserror::Error)]
pub enum PolicyError {
    #[error(
        "refusing to use {path} for game-derived data: it is inside the larp source tree \
         ({root}). Keep game files, caches and outputs outside the repository"
    )]
    InsideRepo { path: PathBuf, root: PathBuf },
    #[error("cannot resolve {path}: {source}")]
    Io {
        path: PathBuf,
        source: std::io::Error,
    },
}

/// Returns `Ok` only if `path` is outside every larp source tree.
///
/// `path` does not have to exist yet. Two checks are made:
/// 1. development builds additionally check the original compile-time path;
/// 2. none of its ancestors contains the [`ROOT_MARKER`] file (catches
///    other clones/copies of the repository).
pub fn ensure_outside_repo(path: &Path) -> Result<(), PolicyError> {
    let resolved = resolve(path)?;

    // Both checks require the same marker. The portable build searches all
    // resolved ancestors, including any checkout it was compiled from.
    #[cfg(not(feature = "chaser-portable"))]
    if let Ok(root) = std::fs::canonicalize(compiled_workspace_root())
        && root.join(ROOT_MARKER).is_file()
        && resolved.starts_with(&root)
    {
        return Err(PolicyError::InsideRepo {
            path: path.to_path_buf(),
            root,
        });
    }

    for ancestor in resolved.ancestors() {
        if ancestor.join(ROOT_MARKER).is_file() {
            return Err(PolicyError::InsideRepo {
                path: path.to_path_buf(),
                root: ancestor.to_path_buf(),
            });
        }
    }
    Ok(())
}

/// Canonicalizes the longest existing prefix of `path` and re-appends the
/// rest, so that paths which do not exist yet can still be compared.
fn resolve(path: &Path) -> Result<PathBuf, PolicyError> {
    let absolute = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .map_err(|source| PolicyError::Io {
                path: path.to_path_buf(),
                source,
            })?
            .join(path)
    };

    let mut existing = absolute.as_path();
    let mut rest = Vec::new();
    loop {
        match std::fs::canonicalize(existing) {
            Ok(canon) => {
                let mut out = canon;
                for component in rest.iter().rev() {
                    out.push(component);
                }
                return Ok(normalize(&out));
            }
            Err(source) => match (existing.parent(), existing.file_name()) {
                (Some(parent), Some(name)) => {
                    rest.push(name.to_os_string());
                    existing = parent;
                }
                _ => {
                    return Err(PolicyError::Io {
                        path: path.to_path_buf(),
                        source,
                    });
                }
            },
        }
    }
}

/// Removes `.` and resolves `..` lexically (only used on the non-existing tail).
fn normalize(path: &Path) -> PathBuf {
    let mut out = PathBuf::new();
    for component in path.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            c => out.push(c),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn marker_guard_rejects_an_uncreated_destination_inside_the_checkout() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("missing/../absent/cache");
        assert!(matches!(ensure_outside_repo(&path), Err(PolicyError::InsideRepo { .. })));
    }

    #[test]
    fn portable_and_development_guards_recognize_another_checkout() {
        let root = std::env::temp_dir().join(format!("larp-marker-test-{}", std::process::id()));
        std::fs::create_dir(&root).unwrap();
        let marker = root.join(ROOT_MARKER);
        std::fs::write(&marker, []).unwrap();
        let result = ensure_outside_repo(&root.join("future/cache"));
        std::fs::remove_file(marker).unwrap();
        std::fs::remove_dir(root).unwrap();
        assert!(matches!(result, Err(PolicyError::InsideRepo { .. })));
    }
}

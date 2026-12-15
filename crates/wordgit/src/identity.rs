//! A document ID directly addresses its repository. The repository records only its owner path
//! so a second copy of the same DOCX cannot work against the owner's history.

use crate::ops::Context;
use std::fs;
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use wordgit_core::{document_id, fsutil, history, journal, Error, Result};

pub(super) const OWNER: &str = "wordgit-document-owner.json";

fn missing(path: &Path) -> bool {
    matches!(path.symlink_metadata(), Err(error) if error.kind() == ErrorKind::NotFound)
}

fn owner(repo: &Path) -> Result<Option<PathBuf>> {
    match fs::read(repo.join(OWNER)) {
        Ok(bytes) => {
            let path: PathBuf = serde_json::from_slice(&bytes)
                .map_err(|_| Error::data("稿件历史绑定记录已损坏。"))?;
            if !path.is_absolute() {
                return Err(Error::data("稿件历史绑定路径无效。"));
            }
            Ok(Some(path))
        }
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(None),
        Err(error) => Err(error.into()),
    }
}

fn set_owner(repo: &Path, path: &Path) -> Result<()> {
    let data = serde_json::to_vec(path).map_err(|_| Error::data("无法记录稿件的当前路径。"))?;
    fsutil::write_durable(&repo.join(OWNER), &data)
}

impl Context {
    fn id_repo_path(&self, id: &str) -> PathBuf {
        self.paths.repositories().join(format!("{id}.git"))
    }

    pub(super) fn legacy_repo_path(&self, path: &Path) -> PathBuf {
        history::repository_for(path, &self.paths.repositories())
    }

    pub(super) fn resolve_history(&self, path: &Path) -> Result<(PathBuf, Option<String>)> {
        if let Some(id) = document_id::read(path)? {
            let repo = self.id_repo_path(&id);
            if owner(&repo)?.is_none()
                && repo == self.legacy_repo_path(path)
                && repo.join("HEAD").is_file()
            {
                let handle = self.repo_at(repo.clone())?;
                let _lock = handle.lock()?;
                if owner(&repo)?.is_none() {
                    set_owner(&repo, path)?;
                }
            }
            if let Some(previous) = owner(&repo)? {
                if fsutil::same_path(&previous, path) {
                    return Ok((repo, Some(id)));
                }
                if missing(&previous) {
                    let handle = self.repo_at(repo.clone())?;
                    let _lock = handle.lock()?;
                    // Recheck after locking: another copy may have claimed this ID meanwhile.
                    if let Some(previous) = owner(&repo)? {
                        if fsutil::same_path(&previous, path) {
                            return Ok((repo, Some(id)));
                        }
                        if missing(&previous) {
                            if journal::read(&handle)?.is_some() {
                                return Err(Error::invalid(
                                    "旧路径有未完成的恢复操作，请先处理再接回历史。",
                                ));
                            }
                            set_owner(&repo, path)?;
                            return Ok((repo, Some(id)));
                        }
                    }
                }
            }
        }
        let legacy = self.legacy_repo_path(path);
        if owner(&legacy)?.is_none() {
            return Ok((legacy, None));
        }
        // A legacy repository at this hash now belongs to an ID, not to this path.
        let unbound = self.paths.repositories().join(format!(
            "unbound-{}.git",
            legacy.file_stem().unwrap().to_string_lossy()
        ));
        Ok((unbound, None))
    }

    pub(super) fn reserve_document_id(&self, path: &Path, repo: &Path) -> Result<String> {
        if repo == self.legacy_repo_path(path) && repo.join("HEAD").is_file() {
            let handle = self.repo_at(repo.to_owned())?;
            let _lock = handle.lock()?;
            if owner(repo)?.is_none() {
                if journal::read(&handle)?.is_some() {
                    return Err(Error::invalid("当前稿有未完成的恢复操作，请先处理。"));
                }
                // Do not claim the legacy repository until the editor has saved this ID.
                return Ok(repo.file_stem().unwrap().to_string_lossy().into_owned());
            }
        }
        fs::create_dir_all(self.paths.repositories())?;
        loop {
            let id = wordgit_core::random_hex(32);
            let repo = self.id_repo_path(&id);
            match fs::create_dir(&repo) {
                Ok(()) => {
                    set_owner(&repo, path)?;
                    return Ok(id);
                }
                Err(error) if error.kind() == ErrorKind::AlreadyExists => continue,
                Err(error) => return Err(error.into()),
            }
        }
    }
}

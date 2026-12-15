//! Runs the real `wordgit serve` binary and exercises the HTTP API: security checks (host, origin,
//! token) and a commit/branch/switch round trip through the same endpoints the add-in uses.

use std::io::{Read, Write};
use std::net::TcpStream;
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

struct Service {
    child: Child,
    home: PathBuf,
    port: u16,
    token: String,
}

impl Drop for Service {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
        let _ = std::fs::remove_dir_all(&self.home);
    }
}

fn free_port() -> u16 {
    std::net::TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port()
}

fn start() -> Service {
    let home = std::env::temp_dir().join(format!(
        "wordgit-svc-{}",
        std::process::id() as u64 * 1000 + free_port() as u64
    ));
    std::fs::create_dir_all(&home).unwrap();
    let port = free_port();
    let child = Command::new(env!("CARGO_BIN_EXE_wordgit"))
        .args(["serve", "--port", &port.to_string()])
        .env("WORDGIT_HOME", &home)
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .unwrap();
    let service_file = home.join("service.json");
    let started = Instant::now();
    while !service_file.exists() {
        assert!(
            started.elapsed() < Duration::from_secs(20),
            "service did not start"
        );
        std::thread::sleep(Duration::from_millis(50));
    }
    std::thread::sleep(Duration::from_millis(100));
    let info: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&service_file).unwrap()).unwrap();
    Service {
        child,
        home,
        port,
        token: info["token"].as_str().unwrap().to_string(),
    }
}

struct Reply {
    status: u16,
    headers: String,
    body: serde_json::Value,
}

fn request(port: u16, method: &str, path: &str, headers: &[(&str, &str)], body: &str) -> Reply {
    let mut stream = TcpStream::connect(("127.0.0.1", port)).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(60)))
        .unwrap();
    let mut text = format!(
        "{method} {path} HTTP/1.1\r\nConnection: close\r\nContent-Length: {}\r\n",
        body.len()
    );
    if !headers.iter().any(|(k, _)| k.eq_ignore_ascii_case("host")) {
        text.push_str(&format!("Host: 127.0.0.1:{port}\r\n"));
    }
    for (key, value) in headers {
        text.push_str(&format!("{key}: {value}\r\n"));
    }
    text.push_str("\r\n");
    text.push_str(body);
    stream.write_all(text.as_bytes()).unwrap();
    let mut response = Vec::new();
    stream.read_to_end(&mut response).unwrap();
    let response = String::from_utf8_lossy(&response).into_owned();
    let (head, body) = response.split_once("\r\n\r\n").unwrap_or((&response, ""));
    let status = head.split(' ').nth(1).unwrap().parse().unwrap();
    let body = serde_json::from_str(body).unwrap_or(serde_json::Value::Null);
    Reply {
        status,
        headers: head.to_lowercase(),
        body,
    }
}

fn api(service: &Service, endpoint: &str, body: serde_json::Value) -> Reply {
    request(
        service.port,
        "POST",
        &format!("/api/v1/{endpoint}"),
        &[
            ("Content-Type", "application/json"),
            ("X-WordGit-Token", &service.token),
            ("Origin", "file://"),
        ],
        &body.to_string(),
    )
}

/// Minimal valid DOCX (stored members) built without extra crates.
fn docx(text: &str) -> Vec<u8> {
    let parts: [(&str, String); 2] = [
        ("[Content_Types].xml", "<Types/>".into()),
        (
            "word/document.xml",
            format!("<w:document><w:t>{text}</w:t></w:document>"),
        ),
    ];
    let mut out = Vec::new();
    let mut central = Vec::new();
    for (name, body) in &parts {
        let offset = out.len() as u32;
        let crc = crc32(body.as_bytes());
        let mut header = Vec::new();
        header.extend_from_slice(&0x0403_4b50u32.to_le_bytes());
        header.extend_from_slice(&[20, 0, 0, 8, 0, 0, 0, 0, 0x21, 0]);
        header.extend_from_slice(&crc.to_le_bytes());
        header.extend_from_slice(&(body.len() as u32).to_le_bytes());
        header.extend_from_slice(&(body.len() as u32).to_le_bytes());
        header.extend_from_slice(&(name.len() as u16).to_le_bytes());
        header.extend_from_slice(&0u16.to_le_bytes());
        header.extend_from_slice(name.as_bytes());
        out.extend_from_slice(&header);
        out.extend_from_slice(body.as_bytes());
        central.extend_from_slice(&0x0201_4b50u32.to_le_bytes());
        central.extend_from_slice(&[20, 0, 20, 0, 0, 8, 0, 0, 0, 0, 0x21, 0]);
        central.extend_from_slice(&crc.to_le_bytes());
        central.extend_from_slice(&(body.len() as u32).to_le_bytes());
        central.extend_from_slice(&(body.len() as u32).to_le_bytes());
        central.extend_from_slice(&(name.len() as u16).to_le_bytes());
        central.extend_from_slice(&[0u8; 12]);
        central.extend_from_slice(&offset.to_le_bytes());
        central.extend_from_slice(name.as_bytes());
    }
    let directory = out.len() as u32;
    out.extend_from_slice(&central);
    out.extend_from_slice(&0x0605_4b50u32.to_le_bytes());
    out.extend_from_slice(&[0, 0, 0, 0, 2, 0, 2, 0]);
    out.extend_from_slice(&(central.len() as u32).to_le_bytes());
    out.extend_from_slice(&directory.to_le_bytes());
    out.extend_from_slice(&[0, 0]);
    out
}

fn crc32(bytes: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &byte in bytes {
        crc ^= byte as u32;
        for _ in 0..8 {
            crc = if crc & 1 != 0 {
                (crc >> 1) ^ 0xEDB8_8320
            } else {
                crc >> 1
            };
        }
    }
    !crc
}

#[test]
fn security_checks() {
    let service = start();
    let port = service.port;
    assert_eq!(request(port, "GET", "/api/v1/ping", &[], "").status, 200);
    // DNS rebinding: wrong Host is refused even with a valid token.
    let rebinding = request(
        port,
        "POST",
        "/api/v1/info",
        &[
            ("Host", "evil.example"),
            ("X-WordGit-Token", &service.token),
        ],
        "{}",
    );
    assert_eq!(rebinding.status, 421);
    // Foreign web pages are refused.
    let foreign = request(
        port,
        "POST",
        "/api/v1/info",
        &[
            ("Origin", "https://evil.example"),
            ("X-WordGit-Token", &service.token),
        ],
        "{}",
    );
    assert_eq!(foreign.status, 403);
    // Missing or wrong token.
    assert_eq!(
        request(port, "POST", "/api/v1/info", &[("Origin", "file://")], "{}").status,
        401
    );
    assert_eq!(
        request(
            port,
            "POST",
            "/api/v1/info",
            &[("X-WordGit-Token", "wrong")],
            "{}"
        )
        .status,
        401
    );
    // The add-in's preflight from file:// pages succeeds with CORS headers.
    let preflight = request(
        port,
        "OPTIONS",
        "/api/v1/status",
        &[
            ("Origin", "file://"),
            ("Access-Control-Request-Method", "POST"),
        ],
        "",
    );
    assert_eq!(preflight.status, 204);
    assert!(preflight
        .headers
        .contains("access-control-allow-origin: file://"));
    let ok = api(&service, "info", serde_json::json!({}));
    assert_eq!(ok.status, 200);
    assert!(ok.headers.contains("access-control-allow-origin: file://"));
    // Service file is private on Unix.
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = std::fs::metadata(service.home.join("service.json"))
            .unwrap()
            .permissions()
            .mode();
        assert_eq!(mode & 0o077, 0);
    }
}

#[cfg(windows)]
#[test]
fn embedded_identity_does_not_auto_inherit_history_for_copies() {
    use serde_json::json;
    use std::fs;
    use wordgit_core::history::Repo;

    let service = start();
    let original = service.home.join("原稿.docx");
    let copy = service.home.join("副本.docx");
    let moved = service.home.join("换盘后的稿件.docx");
    let original_id = "a".repeat(32);
    let initial_content = docx("原稿内容");
    fs::write(&original, &initial_content).unwrap();
    let first = api(
        &service,
        "commit",
        json!({"document": original, "message": "初稿", "documentId": original_id}),
    );
    assert_eq!(first.status, 200, "{:?}", first.body);
    let head = &first.body["commit"];
    let status = api(&service, "status", json!({"document": original}));
    assert_eq!(status.body["documentId"], original_id);
    let repo = Repo::open(
        PathBuf::from(status.body["repository"].as_str().unwrap()),
        None,
        None,
    )
    .unwrap();
    let git = |args: &[&str]| {
        repo.git()
            .invoke(None, None, args)
            .unwrap()
            .checked()
            .unwrap()
    };
    git(&[
        "config",
        "remote.origin.url",
        "https://github.com/example/manuscript.git",
    ]);
    git(&["config", "branch.main.remote", "origin"]);
    git(&["config", "branch.main.merge", "refs/heads/main"]);
    assert_eq!(
        api(
            &service,
            "branch/create",
            json!({"document": original, "name": "review", "revision": head})
        )
        .status,
        200
    );
    fs::write(&original, docx("只有远程保存的版本")).unwrap();
    let remote = api(
        &service,
        "commit",
        json!({"document": original, "message": "远程稿", "documentId": original_id}),
    );
    assert_eq!(remote.status, 200, "{:?}", remote.body);
    let remote_head = remote.body["commit"].as_str().unwrap();
    git(&["update-ref", "refs/remotes/origin/main", remote_head]);
    git(&[
        "symbolic-ref",
        "refs/remotes/origin/HEAD",
        "refs/remotes/origin/main",
    ]);
    git(&["update-ref", "refs/heads/main", head.as_str().unwrap()]);
    git(&["pack-refs", "--all"]);

    fs::write(&copy, docx("复制后编辑过")).unwrap();
    let linked = api(
        &service,
        "history/relink/auto",
        json!({"document": copy, "documentId": original_id}),
    );
    assert_eq!(linked.status, 200, "{:?}", linked.body);
    assert_eq!(linked.body["linked"], false);
    let status = api(&service, "status", json!({"document": copy}));
    assert!(status.body["head"].is_null());
    let status = api(&service, "status", json!({"document": original}));
    assert_eq!(&status.body["head"], head);
    assert_eq!(status.body["remote"]["linked"], true);
    assert_eq!(status.body["remote"]["remote_tip"], remote_head);

    // An embedded ID alone cannot distinguish a cross-volume move from copy + delete.
    fs::copy(&original, &moved).unwrap();
    fs::remove_file(&original).unwrap();
    let linked = api(
        &service,
        "history/relink/auto",
        json!({"document": moved, "documentId": original_id}),
    );
    assert_eq!(linked.status, 200, "{:?}", linked.body);
    assert_eq!(linked.body["linked"], false);
    assert!(repo.exists());
}

#[cfg(windows)]
#[test]
fn recreating_deleted_document_at_same_path_starts_new_history() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let document = service.home.join("同名稿件.docx");
    fs::write(&document, docx("旧稿内容")).unwrap();
    let committed = api(&service, "commit", json!({"document": document, "message": "旧稿提交"}));
    assert_eq!(committed.status, 200, "{:?}", committed.body);
    let old_status = api(&service, "status", json!({"document": document}));
    let old_repository = PathBuf::from(old_status.body["repository"].as_str().unwrap());
    let old_identity = fs::read(service.home.join("repositories/.wordgit-file-identities")
        .join(old_repository.file_name().unwrap()).with_extension("json")).unwrap();

    fs::remove_file(&document).unwrap();
    fs::write(&document, docx("全新文件内容")).unwrap();
    let new_status = api(&service, "status", json!({"document": document}));
    assert_eq!(new_status.status, 200, "{:?}", new_status.body);
    assert!(new_status.body["head"].is_null());
    assert_ne!(new_status.body["repository"], json!(old_repository));
    assert!(old_repository.join("HEAD").is_file());
    assert_eq!(fs::read(service.home.join("repositories/.wordgit-file-identities")
        .join(old_repository.file_name().unwrap()).with_extension("json")).unwrap(), old_identity);
}

#[cfg(windows)]
#[test]
fn auto_relinks_windows_rename_but_not_copies() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let old = service.home.join("旧名.docx");
    fs::write(&old, docx("初稿")).unwrap();
    let committed = api(
        &service,
        "commit",
        json!({ "document": old, "message": "初稿" }),
    );
    assert_eq!(committed.status, 200, "{:?}", committed.body);
    let folder = service.home.join("新文件夹");
    fs::create_dir(&folder).unwrap();
    let moved = folder.join("新名.docx");
    let copy = folder.join("副本.docx");
    fs::copy(&old, &copy).unwrap();
    assert_eq!(
        api(&service, "history/relink/auto", json!({ "document": copy })).body["linked"],
        false
    );
    fs::rename(&old, &moved).unwrap();
    assert_eq!(
        api(&service, "history/relink/auto", json!({ "document": copy })).body["linked"],
        false
    );
    let changed = docx("移动后继续编辑");
    fs::write(&moved, &changed).unwrap();
    let linked = api(
        &service,
        "history/relink/auto",
        json!({ "document": moved }),
    );
    assert_eq!(linked.status, 200, "{:?}", linked.body);
    assert_eq!(linked.body["linked"], true);
    let status = api(&service, "status", json!({ "document": moved }));
    assert_eq!(status.body["head"], committed.body["commit"]);
    assert_eq!(status.body["workingState"], "changed");
    assert_eq!(fs::read(&moved).unwrap(), changed);
    let renamed_again = folder.join("再次改名.docx");
    fs::rename(&moved, &renamed_again).unwrap();
    let linked = api(
        &service,
        "history/relink/auto",
        json!({ "document": renamed_again }),
    );
    assert_eq!(linked.status, 200, "{:?}", linked.body);
    assert_eq!(linked.body["linked"], true);
    assert_eq!(
        api(
            &service,
            "history/relink/auto",
            json!({ "document": renamed_again })
        )
        .body["linked"],
        false
    );
}

#[test]
fn copies_document_with_independent_history() {
    use serde_json::json;
    use std::fs;
    use wordgit_core::history::Repo;

    let service = start();
    let source = service.home.join("原稿.docx");
    let target = service.home.join("副本.docx");
    fs::write(&source, docx("初稿")).unwrap();
    let first = api(
        &service,
        "commit",
        json!({"document": source, "message": "初稿"}),
    );
    assert_eq!(first.status, 200, "{:?}", first.body);
    let source_status = api(&service, "status", json!({"document": source}));
    let source_repo = PathBuf::from(source_status.body["repository"].as_str().unwrap());
    let copied = api(
        &service,
        "history/copy",
        json!({
            "sourceDocument": source,
            "targetDocument": target,
        }),
    );
    assert_eq!(copied.status, 200, "{:?}", copied.body);
    assert_eq!(copied.body["document"], json!(target));
    assert_eq!(fs::read(&source).unwrap(), fs::read(&target).unwrap());

    let target_status = api(&service, "status", json!({"document": target}));
    assert_eq!(target_status.body["head"], first.body["commit"]);
    assert_ne!(target_status.body["repository"], json!(source_repo));
    assert_eq!(target_status.body["remote"]["linked"], false);

    fs::write(&target, docx("副本的新内容")).unwrap();
    let target_commit = api(
        &service,
        "commit",
        json!({"document": target, "message": "副本修改"}),
    );
    assert_eq!(target_commit.status, 200, "{:?}", target_commit.body);
    assert_eq!(
        api(&service, "status", json!({"document": source})).body["head"],
        first.body["commit"]
    );
    assert_ne!(target_commit.body["commit"], first.body["commit"]);
    assert!(Repo::open(
        PathBuf::from(target_status.body["repository"].as_str().unwrap()),
        None,
        None
    )
    .unwrap()
    .exists());
}

#[test]
fn cleans_history_for_deleted_documents_only() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let source = service.home.join("待删除.docx");
    let kept = service.home.join("保留.docx");
    fs::write(&source, docx("待删除稿件")).unwrap();
    fs::write(&kept, docx("保留稿件")).unwrap();
    assert_eq!(api(&service, "commit", json!({"document": source, "message": "初稿"})).status, 200);
    assert_eq!(api(&service, "commit", json!({"document": kept, "message": "初稿"})).status, 200);
    let source_repo = api(&service, "status", json!({"document": source})).body["repository"].as_str().unwrap().to_owned();
    let kept_repo = api(&service, "status", json!({"document": kept})).body["repository"].as_str().unwrap().to_owned();
    fs::remove_file(&source).unwrap();

    let cleaned = api(&service, "history/cleanup-deleted", json!({}));
    assert_eq!(cleaned.status, 200, "{:?}", cleaned.body);
    assert_eq!(cleaned.body["removed"], 1);
    assert!(!std::path::Path::new(&source_repo).exists());
    assert!(std::path::Path::new(&kept_repo).exists());
}

#[test]
fn manual_relink_preserves_current_history_and_document() {
    use serde_json::json;
    let service = start();
    let document = service.home.join("当前.docx");
    let source = service.home.join("原稿.docx");
    for path in [&document, &source] {
        std::fs::write(path, docx(path.to_str().unwrap())).unwrap();
        assert_eq!(api(&service, "commit", json!({"document": path, "message": "初稿"})).status, 200);
    }
    let status = |path: &PathBuf| api(&service, "status", json!({"document": path})).body;
    let old = status(&document);
    let selected = status(&source);
    let bytes = std::fs::read(&document).unwrap();
    let mut req = json!({"document": document, "repository": selected["repository"]});
    let preview = "history/relink-repository/preview";
    let apply = "history/relink-repository/apply";
    let result = api(&service, preview, req.clone());
    assert_eq!(result.status, 200, "{:?}", result.body);
    req["expectedHead"] = result.body["head"].clone();
    req["expectedBranch"] = result.body["branch"].clone();
    assert_eq!(api(&service, apply, req.clone()).status, 400);
    req["backupCurrent"] = result.body["currentState"].clone();
    let linked = api(&service, apply, req.clone());
    assert_eq!(linked.status, 200, "{:?}", linked.body);
    assert_eq!(status(&document)["head"], selected["head"]);
    assert_eq!(status(&source)["head"], selected["head"]);
    assert_eq!(std::fs::read(&document).unwrap(), bytes);
    assert_eq!(api(&service, apply, req.clone()).status, 400);
    req["repository"] = old["repository"].clone();
    assert_eq!(api(&service, preview, req.clone()).status, 400);
    req["repository"] = linked.body["backup"].clone();
    assert_eq!(api(&service, preview, req).body["head"], old["head"]);
}

#[test]
fn relinks_renamed_document_without_changing_either_copy() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let old = service.home.join("旧稿.docx");
    let new = service.home.join("新稿.docx");
    let original = docx("已提交的内容");
    fs::write(&old, &original).unwrap();
    let commit = api(
        &service,
        "commit",
        json!({ "document": old, "message": "送审版" }),
    );
    assert_eq!(commit.status, 200, "{:?}", commit.body);
    let head = &commit.body["commit"];
    assert_eq!(
        api(
            &service,
            "branch/create",
            json!({ "document": old, "name": "review", "revision": head })
        )
        .status,
        200
    );
    let old_status = api(&service, "status", json!({ "document": old }));
    let old_repo = PathBuf::from(old_status.body["repository"].as_str().unwrap());
    fs::rename(&old, &new).unwrap();
    let changed = docx("改名后继续写的内容");
    fs::write(&new, &changed).unwrap();
    let mut request = json!({ "document": new, "previousDocument": old });
    let preview = api(&service, "history/relink/preview", request.clone());
    assert_eq!(preview.status, 200, "{:?}", preview.body);
    assert_eq!(&preview.body["head"], head);
    assert_eq!(preview.body["matches"], false);
    assert!(preview.body["branches"]
        .as_array()
        .unwrap()
        .contains(&json!("review")));
    request["expectedHead"] = json!("stale");
    request["expectedBranch"] = preview.body["branch"].clone();
    assert_eq!(
        api(&service, "history/relink/apply", request.clone()).status,
        400
    );
    request["expectedHead"] = head.clone();
    let applied = api(&service, "history/relink/apply", request.clone());
    assert_eq!(applied.status, 200, "{:?}", applied.body);
    assert_eq!(api(&service, "history/relink/apply", request).status, 400);
    assert!(old_repo.is_dir());
    assert_eq!(fs::read(&new).unwrap(), changed);
    let status = api(&service, "status", json!({ "document": new }));
    assert_eq!(&status.body["head"], head);
    assert_eq!(status.body["workingState"], "changed");
    let exported = api(
        &service,
        "version/preview",
        json!({ "document": new, "revision": head }),
    );
    assert_eq!(exported.status, 200, "{:?}", exported.body);
    assert_eq!(
        fs::read(exported.body["file"].as_str().unwrap()).unwrap(),
        original
    );
}

#[test]
fn commit_branch_switch_round_trip() {
    let service = start();
    let folder = service.home.join("docs");
    std::fs::create_dir_all(&folder).unwrap();
    let document = folder.join("论文.docx");
    std::fs::write(&document, docx("第一版")).unwrap();
    let path = document.to_string_lossy().into_owned();

    let status = api(&service, "status", serde_json::json!({ "document": path }));
    assert_eq!(status.status, 200, "{:?}", status.body);
    assert_eq!(status.body["workingState"], "noCommit");

    let first = api(
        &service,
        "commit",
        serde_json::json!({ "document": path, "message": "初稿", "author": "测试" }),
    );
    assert_eq!(first.status, 200, "{:?}", first.body);
    let first_id = first.body["commit"].as_str().unwrap().to_string();
    let working = serde_json::json!({ "document": path, "workingOnly": true });
    let clean = api(&service, "status", working.clone());
    assert_eq!(clean.body, serde_json::json!({ "workingState": "clean" }));

    std::fs::write(&document, docx("第二版")).unwrap();
    let changed = api(&service, "status", working);
    assert_eq!(
        changed.body,
        serde_json::json!({ "workingState": "changed" })
    );
    let stale = api(
        &service,
        "commit",
        serde_json::json!({ "document": path, "message": "x", "expectedHead": "0".repeat(40) }),
    );
    assert_eq!(stale.status, 400);
    assert!(stale.body["error"].as_str().unwrap().contains("已变化"));
    let second = api(
        &service,
        "commit",
        serde_json::json!({ "document": path, "message": "第二版", "author": "测试" }),
    );
    let second_id = second.body["commit"].as_str().unwrap().to_string();

    let created = api(
        &service,
        "branch/create",
        serde_json::json!({ "document": path, "name": "review", "revision": first_id }),
    );
    assert_eq!(created.status, 200, "{:?}", created.body);

    let prepared = api(
        &service,
        "branch/switch",
        serde_json::json!({ "document": path, "name": "review" }),
    );
    assert_eq!(prepared.status, 200, "{:?}", prepared.body);
    assert_eq!(prepared.body["changesFile"], true);
    let current = || api(&service, "branch/current", serde_json::json!({ "document": path })).body;
    assert_eq!(current(), serde_json::json!({ "branch": "main" }));
    let applied = api(
        &service,
        "plan/apply",
        serde_json::json!({ "plan": prepared.body["plan"] }),
    );
    assert_eq!(applied.status, 200, "{:?}", applied.body);
    assert_eq!(std::fs::read(&document).unwrap(), docx("第一版"));
    assert_eq!(current(), serde_json::json!({ "branch": "review" }));
    // A plan is single-use.
    assert_eq!(
        api(
            &service,
            "plan/apply",
            serde_json::json!({ "plan": prepared.body["plan"] })
        )
        .status,
        400
    );

    let status = api(&service, "status", serde_json::json!({ "document": path }));
    assert_eq!(status.body["branch"], "review");
    assert_eq!(status.body["workingState"], "clean");
    assert_eq!(status.body["graph"].as_array().unwrap().len(), 2);

    // Restore the second version onto review: commits the current draft first, then a new commit.
    let restore = api(
        &service,
        "version/restore",
        serde_json::json!({ "document": path, "revision": second_id, "author": "测试" }),
    );
    assert_eq!(restore.status, 200, "{:?}", restore.body);
    let applied = api(
        &service,
        "plan/apply",
        serde_json::json!({ "plan": restore.body["plan"] }),
    );
    assert_eq!(applied.status, 200, "{:?}", applied.body);
    assert_eq!(std::fs::read(&document).unwrap(), docx("第二版"));

    // Preview and compare produce session files.
    let preview = api(
        &service,
        "version/preview",
        serde_json::json!({ "document": path, "revision": first_id }),
    );
    let file = PathBuf::from(preview.body["file"].as_str().unwrap());
    assert_eq!(std::fs::read(&file).unwrap(), docx("第一版"));
    let preview_status = api(
        &service,
        "status",
        serde_json::json!({ "document": file.to_string_lossy() }),
    );
    assert_eq!(preview_status.body["session"], true);

    // Malformed requests get a readable error.
    let bad = api(
        &service,
        "commit",
        serde_json::json!({ "message": "缺少文档" }),
    );
    assert_eq!(bad.status, 400);
    assert!(bad.body["error"].as_str().unwrap().contains("请求格式错误"));
}

#[test]
fn adopts_existing_history_when_current_store_is_empty() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let document = service.home.join("原稿.docx");
    let original = docx("已有历史");
    fs::write(&document, &original).unwrap();
    let committed = api(
        &service,
        "commit",
        json!({ "document": document, "message": "初稿" }),
    );
    assert_eq!(committed.status, 200, "{:?}", committed.body);

    let target = service.home.join("已有数据目录");
    fs::create_dir(&target).unwrap();
    let source = service.home.join("repositories");
    fs::rename(&source, target.join("repositories")).unwrap();
    fs::create_dir(&source).unwrap();
    let adopted = api(
        &service,
        "settings/data-directory",
        json!({ "directory": target }),
    );
    assert_eq!(adopted.status, 200, "{:?}", adopted.body);
    assert_eq!(adopted.body["dataDirectory"], json!(target));
    let status = api(&service, "status", json!({ "document": document }));
    assert_eq!(status.body["head"], committed.body["commit"]);
    let preview = api(
        &service,
        "version/preview",
        json!({ "document": document, "revision": committed.body["commit"] }),
    );
    assert_eq!(preview.status, 200, "{:?}", preview.body);
    assert_eq!(
        fs::read(preview.body["file"].as_str().unwrap()).unwrap(),
        original
    );
}

#[test]
fn moves_history_without_invalidating_review_sessions() {
    use serde_json::json;
    use std::fs;

    let service = start();
    let document = service.home.join("原稿.docx");
    let old_content = docx("初稿");
    fs::write(&document, &old_content).unwrap();
    let first = api(
        &service,
        "commit",
        json!({ "document": document, "message": "初稿" }),
    );
    assert_eq!(first.status, 200, "{:?}", first.body);
    let first_id = &first.body["commit"];
    fs::write(&document, docx("新稿")).unwrap();
    let latest = api(
        &service,
        "commit",
        json!({ "document": document, "message": "新稿" }),
    );
    assert_eq!(latest.status, 200, "{:?}", latest.body);
    let source = service.home.join("repositories");
    let subdirectory = source.join("错误");
    assert_eq!(
        api(
            &service,
            "settings/data-directory",
            json!({ "directory": subdirectory })
        )
        .status,
        400
    );
    assert!(!subdirectory.exists());

    let preview = api(
        &service,
        "version/preview",
        json!({ "document": document, "revision": first_id }),
    );
    let preview_path = preview.body["file"].as_str().unwrap();
    let target = service.home.join("新的历史目录");
    fs::create_dir_all(target.join("repositories")).unwrap();
    let sentinel = target.join("repositories/keep.txt");
    fs::write(&sentinel, b"existing history").unwrap();
    assert_eq!(
        api(
            &service,
            "settings/data-directory",
            json!({ "directory": target })
        )
        .status,
        400
    );
    assert_eq!(fs::read(&sentinel).unwrap(), b"existing history");
    assert!(source.is_dir());
    fs::remove_file(&sentinel).unwrap();

    let pending = api(
        &service,
        "version/restore",
        json!({ "document": document, "revision": first_id }),
    );
    assert_eq!(pending.status, 200, "{:?}", pending.body);
    assert_eq!(
        api(
            &service,
            "settings/data-directory",
            json!({ "directory": target })
        )
        .status,
        400
    );
    assert_eq!(
        api(
            &service,
            "plan/cancel",
            json!({ "plan": pending.body["plan"] })
        )
        .status,
        200
    );

    let moved = api(
        &service,
        "settings/data-directory",
        json!({ "directory": target }),
    );
    assert_eq!(moved.status, 200, "{:?}", moved.body);
    assert_eq!(moved.body["dataDirectory"], json!(target));
    assert!(!source.exists());
    let status = api(&service, "status", json!({ "document": document }));
    assert_eq!(status.body["head"], latest.body["commit"]);
    assert_eq!(
        api(&service, "status", json!({ "document": preview_path })).body["session"],
        true
    );
    assert_eq!(fs::read(preview_path).unwrap(), old_content);

    let cli = Command::new(env!("CARGO_BIN_EXE_wordgit"))
        .arg("data-directory")
        .env("WORDGIT_HOME", &service.home)
        .output()
        .unwrap();
    assert!(cli.status.success());
    assert_eq!(
        String::from_utf8_lossy(&cli.stdout).trim(),
        target.to_string_lossy()
    );
    let offline = service.home.join("离线磁盘");
    fs::rename(&target, &offline).unwrap();
    assert_eq!(
        api(&service, "status", json!({ "document": document })).status,
        400
    );
    assert!(!target.exists());
    fs::rename(offline, &target).unwrap();

    let restore = api(
        &service,
        "version/restore",
        json!({ "document": document, "revision": first_id }),
    );
    let applied = api(
        &service,
        "plan/apply",
        json!({ "plan": restore.body["plan"] }),
    );
    assert_eq!(applied.status, 200, "{:?}", applied.body);
    assert_eq!(fs::read(&document).unwrap(), old_content);
    let returned = api(
        &service,
        "settings/data-directory",
        json!({ "directory": service.home }),
    );
    assert_eq!(returned.status, 200, "{:?}", returned.body);
    assert!(source.is_dir());
    assert_eq!(
        api(&service, "status", json!({ "document": document })).body["workingState"],
        "clean"
    );
}

// WordGit for WPS Writer — ribbon callbacks (loaded by the hidden main page).
(function (global) {
    "use strict";
    var WG = global.WordGit;

    var ACTIONS = {
        WordGitCommit: function () { return WG.commit(); },
        WordGitHistory: function () { WG.showPane(); },
        WordGitPreview: function () { return WG.preview(); },
        WordGitCreateBranch: function () { return WG.createBranch(); },
        WordGitSwitchBranch: function () { return WG.switchBranch(); },
        WordGitMergeBranch: function () { return WG.mergeBranch(); },
        WordGitDeleteBranch: function () { return WG.deleteBranch(); },
        WordGitImportReview: function () { return WG.importReview(); },
        WordGitCompare: function () { return WG.compareVersions(); },
        WordGitLinkRemote: function () { return WG.linkRemote(); },
        WordGitCloneRemote: function () { return WG.cloneRemote(); },
        WordGitFetchRemote: function () { return WG.fetchRemote(); },
        WordGitPullRemote: function () { return WG.pullRemote(); },
        WordGitPushRemote: function () { return WG.pushRemote(); },
        WordGitExport: function () { return WG.exportVersion(); },
        WordGitRestore: function () { return WG.restoreVersion(); },
        WordGitAbout: function () { return WG.about(); },
        WordGitUpdates: function () { return WG.showUpdates(); },
        WordGitDataDirectory: function () { return WG.dataDirectory(); }
    };

    var IMAGES = {
        WordGitCommit: "commit", WordGitHistory: "graph", WordGitPreview: "preview",
        WordGitCreateBranch: "branch-new", WordGitSwitchBranch: "branch-switch", WordGitMergeBranch: "merge",
        WordGitDeleteBranch: "branch-delete", WordGitImportReview: "review", WordGitCompare: "compare",
        WordGitLinkRemote: "link", WordGitCloneRemote: "clone", WordGitFetchRemote: "fetch",
        WordGitPullRemote: "pull", WordGitPushRemote: "push", WordGitExport: "export", WordGitRestore: "restore",
        WordGitAbout: "about", WordGitUpdates: "fetch", WordGitDataDirectory: "preview"
    };

    var branchPath = null, branchTimer, requestId = 0;

    function publishBranch(branch) {
        try { WG.app().StatusBar = branch || ""; }
        catch (_) { /* StatusBar is unavailable in some WPS builds. */ }
    }

    function activePath() {
        try { return WG.localPath(WG.activeDocument(), false); }
        catch (_) { return null; }
    }

    async function refreshBranch(ribbonUI, force) {
        var path = activePath();
        if (!force && path === branchPath) return;
        var id = ++requestId;
        function display(branch) {
            publishBranch(branch);
            try { ribbonUI.InvalidateControl("WordGitTab"); }
            catch (_) { try { ribbonUI.Invalidate(); } catch (_) {} }
        }
        if (path !== branchPath) display(null);
        branchPath = path;
        if (!path) return;
        try {
            var result = await WG.call("branch/current", { document: path });
            if (id === requestId && path === activePath()) display(result.branch);
        } catch (_) { if (id === requestId) display(null); }
    }

    global.OnAddinLoad = function (ribbonUI) {
        var app = WG.app();
        if (app && typeof app.ribbonUI !== "object") app.ribbonUI = ribbonUI;
        clearInterval(branchTimer);
        branchTimer = setInterval(function () { refreshBranch(ribbonUI, false); }, 600);
        setTimeout(WG.showNotices, 3000);
        return true;
    };

    global.OnAction = function (control) {
        var action = ACTIONS[control.Id];
        if (action) {
            if (control.Id !== "WordGitUpdates") WG.scheduleUpdateCheck();
            // Ribbon callbacks must return immediately; flows run asynchronously.
            setTimeout(function () {
                Promise.resolve(action()).catch(function (error) { WG.notify(WG.errorText(error)); })
                    .then(function () { return refreshBranch(WG.app().ribbonUI, true); });
            }, 0);
        }
        return true;
    };

    global.GetImage = function (control) {
        return "images/" + (IMAGES[control.Id] || "about") + ".svg";
    };

    global.GetLabel = function (control) {
        if (control.Id === "WordGitTab") return "WordGit";
        if (control.Id === "WordGitAbout") return "WordGit " + (global.WORDGIT_VERSION || "");
        return "";
    };
})(window);

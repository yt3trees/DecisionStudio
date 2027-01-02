using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendMediumFixesTests
{
    private static string WwwRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Decision.Web", "wwwroot");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void KitGatePreview_SendsInputValues()
    {
        var kitJs = File.ReadAllText(Path.Combine(WwwRoot(), "kit.js"));
        var fn = Regex.Match(kitJs, @"async function previewGate\(items, profile, focusWhich\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fn.Success, "previewGate not found in kit.js");
        Assert.Contains("inputValues: x.rec.execution.inputValues || null", fn.Value);
    }

    [Fact]
    public void HomeSaveProposals_ChecksServerExistenceForNewKeys()
    {
        var homeJs = File.ReadAllText(Path.Combine(WwwRoot(), "home.js"));
        var fn = Regex.Match(homeJs, @"async function assertUntouched\(kind, key, url, pick\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fn.Success, "assertUntouched not found in home.js");
        Assert.Contains("e.status === 404", fn.Value);
        Assert.Contains("existing = await api(url)", fn.Value);
        Assert.Contains("home.changed", fn.Value);
    }

    [Fact]
    public void HomeWithAbsoluteInput_JoinsPosixAndWindowsPathsCleanly()
    {
        var homeJs = File.ReadAllText(Path.Combine(WwwRoot(), "home.js"));
        var fn = Regex.Match(homeJs, @"function joinInputPath\(root, p\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fn.Success, "joinInputPath not found in home.js");
        Assert.Contains("base.startsWith('/')", fn.Value);
        Assert.Contains("isAbsolute(p)", fn.Value);
        Assert.Contains("base + '/' + rel.replace(/\\\\/g, '/')", fn.Value);
        Assert.Contains("base + '\\\\' + rel.replace(/\\//g, '\\\\')", fn.Value);

        var wrap = Regex.Match(homeJs, @"function withAbsoluteInput\(pipeline\)\s*\{[\s\S]*?\n  \}");
        Assert.True(wrap.Success, "withAbsoluteInput not found in home.js");
        Assert.Contains("joinInputPath(root, p)", wrap.Value);
        Assert.DoesNotContain("root + '\\\\'", wrap.Value);
    }

    [Fact]
    public void FirstRun_TourRemovesTenSecondCutoffAndTriggersOnNavigation()
    {
        var tourJs = File.ReadAllText(Path.Combine(WwwRoot(), "tour.js"));
        Assert.DoesNotContain("< 10000", tourJs);
        Assert.Contains("hashchange", tourJs);
        Assert.Contains("window.checkGuidedTourAutoStart = maybeAutoStart;", tourJs);

        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        Assert.Contains("window.checkGuidedTourAutoStart?.();", appJs);
        Assert.Contains("meta.seedWarning", appJs);
        Assert.Contains("toast.seedWarning", appJs);

        var i18nJs = File.ReadAllText(Path.Combine(WwwRoot(), "i18n.js"));
        Assert.Equal(2, Regex.Matches(i18nJs, @"'toast\.seedWarning':").Count);
    }

    [Fact]
    public void WindowManagement_SyncsStateHandlesSettingsAndPrintAndHasPrintStyles()
    {
        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        Assert.Contains("function syncDesktopWindowState()", appJs);
        Assert.Contains("type: 'windowState'", appJs);
        Assert.Contains("window.kitPipeline?.isDirtyRaw", appJs);
        Assert.Contains("case 'settings': return openProviderModal();", appJs);
        Assert.Contains("case 'print': return window.print();", appJs);

        var pipeJs = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));
        Assert.Contains("window.syncDesktopWindowState?.();", pipeJs);
        Assert.Contains("function isPipelineDirtyRaw()", pipeJs);
        Assert.Contains("isDirtyRaw: isPipelineDirtyRaw", pipeJs);
        Assert.Contains("if (pState.formSyncSuspended > 0 || pState.syncingForm) return;", pipeJs);

        var css = File.ReadAllText(Path.Combine(WwwRoot(), "styles.css"));
        Assert.Contains("@media print", css);
        Assert.Contains("#sidebar", css);
        Assert.Contains("#chatDrawer", css);
        Assert.Contains(".modal-backdrop", css);
    }

    [Fact]
    public void KeyboardNav_TreesRowsAndChatResizerAreAccessible()
    {
        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        Assert.Contains("function setupTreeKeyboardNav()", appJs);
        Assert.Contains("setupTreeKeyboardNav();", appJs);
        Assert.Contains("window.isImeComposing?.(e)", appJs);
        Assert.Contains("ArrowDown", appJs);
        Assert.Contains("ArrowUp", appJs);
        Assert.Contains("ArrowRight", appJs);
        Assert.Contains("ArrowLeft", appJs);
        Assert.Contains("role=\"treeitem\" tabindex=\"0\"", appJs);
        Assert.Contains("class=\"batch-row-clickable ${selected}\" tabindex=\"0\"", appJs);
        Assert.Contains("class=\"history-row history-run-row\" tabindex=\"0\"", appJs);
        Assert.Contains("class=\"history-row${child ? ' history-child-row' : ''}\" tabindex=\"0\"", appJs);

        var pipeJs = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));
        Assert.Contains("role=\"treeitem\" tabindex=\"0\"", pipeJs);
        Assert.Contains("class=\"batch-row-clickable\" tabindex=\"0\"", pipeJs);
        Assert.Contains("pipe-branch-item ${isSel ? 'is-selected' : ''} ${b.enabled === false ? 'is-disabled' : ''}\" tabindex=\"0\" role=\"button\"", pipeJs);

        var css = File.ReadAllText(Path.Combine(WwwRoot(), "styles.css"));
        Assert.Contains(".tree-item:focus-within .tree-row-actions", css);
        Assert.Contains(".tree-item:focus-visible", css);

        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.Matches(@"id=""chatResizer""[^>]*tabindex=""0""[^>]*aria-valuemin=""300""[^>]*aria-valuemax=""820""", html);

        var chatJs = File.ReadAllText(Path.Combine(WwwRoot(), "chat.js"));
        Assert.Contains("handle.setAttribute('aria-valuenow', String(w));", chatJs);
        Assert.Contains("handle.addEventListener('keydown'", chatJs);
        Assert.Contains("if (e.key === 'ArrowLeft') next = current + 16;", chatJs);
        Assert.Contains("if (e.key === 'ArrowRight') next = current - 16;", chatJs);
    }

    [Fact]
    public void Modals_AllHaveDialogSemanticsFocusRestoreAndEscapePriority()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var backdrops = Regex.Matches(html, @"<div\s+id=""([^""]+)""[^>]*class=""modal-backdrop[^""]*""[^>]*>\s*<div\s+([^>]*class=""modal-dialog[^""]*""[^>]*)>");
        Assert.Equal(21, backdrops.Count);
        foreach (Match m in backdrops)
        {
            var id = m.Groups[1].Value;
            var attrs = m.Groups[2].Value;
            Assert.True(attrs.Contains(@"role=""dialog""", StringComparison.Ordinal), $"{id} missing role=\"dialog\"");
            Assert.True(attrs.Contains(@"aria-modal=""true""", StringComparison.Ordinal), $"{id} missing aria-modal=\"true\"");
            var labelMatch = Regex.Match(attrs, @"aria-labelledby=""([^""]+)""");
            Assert.True(labelMatch.Success, $"{id} missing aria-labelledby");
            var labelId = labelMatch.Groups[1].Value;
            Assert.True(html.Contains($@"id=""{labelId}""", StringComparison.Ordinal), $"{id} aria-labelledby target '{labelId}' not found in index.html");
        }

        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        var escIdx = appJs.IndexOf("else if (e.key === 'Escape' && !window.isImeComposing?.(e))", StringComparison.Ordinal);
        Assert.True(escIdx > 0, "Escape handler must guard with !window.isImeComposing?.(e)");
        var escBlock = appJs.Substring(escIdx, Math.Min(600, appJs.Length - escIdx));
        var closeIdx = escBlock.IndexOf("closeModal(top.id);", StringComparison.Ordinal);
        var chatReturnIdx = escBlock.IndexOf("if (e.target.closest?.('#chatDrawer')) return;", StringComparison.Ordinal);
        Assert.True(closeIdx > 0 && chatReturnIdx > closeIdx, "Escape must close the topmost open modal before returning early for #chatDrawer.");

        Assert.Contains("if (opener && nextTop.contains(opener) && isVisibleEl(opener))", appJs);
        Assert.Contains("new MutationObserver(", appJs);
    }

    [Fact]
    public void Localization_OcrUnavailableHtmlAttrsTemplatesAndPathExamplesAreCovered()
    {
        var imageUi = File.ReadAllText(Path.Combine(WwwRoot(), "image-ui.js"));
        Assert.Contains("if (code === 'ocr_unavailable')", imageUi);

        var homeJs = File.ReadAllText(Path.Combine(WwwRoot(), "home.js"));
        Assert.True(homeJs.IndexOf("st.available === false", StringComparison.Ordinal) < homeJs.IndexOf("!st.hasJapanese", StringComparison.Ordinal));
        Assert.Contains("'ocr_unavailable'", homeJs);

        var pipeJs = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));
        Assert.True(pipeJs.IndexOf("st.available === false", StringComparison.Ordinal) < pipeJs.IndexOf("!st.hasJapanese", StringComparison.Ordinal));
        Assert.Contains("warningBannerHtml('ocr_unavailable'", pipeJs);
        Assert.Contains("t('pipe.unselected')", pipeJs);
        Assert.DoesNotContain("'(未選択)'", pipeJs);
        Assert.Contains("hideWindowsOnlyTemplates", pipeJs);
        Assert.Contains("sampleOutPath(", pipeJs);
        Assert.Contains("sampleDataInput(", pipeJs);

        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.Contains("<kbd data-non-mac-shortcut>F1</kbd>", html);
        var untranslatedAria = Regex.Matches(html, @"<[^>]+>")
            .Select(m => m.Value)
            .Where(tag => tag.Contains(@"aria-label=""", StringComparison.Ordinal) && !tag.Contains(@"data-i18n-aria-label=""", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(untranslatedAria);
        Assert.Contains("id=\"flowCollapseBtn\"", html);
        Assert.Matches(@"id=""flowCollapseBtn""[^>]*data-i18n-title=""flow\.collapse""", html);
        Assert.Matches(@"id=""chatResizer""[^>]*data-i18n-title=""chat\.resizeTitle""[^>]*|id=""chatResizer""[^>]*data-i18n-aria-label=""chat\.resize""", html);
        Assert.Matches(@"id=""chatSlashBtn""[^>]*data-i18n-title=""chat\.commandsTitle""", html);

        var guardJs = File.ReadAllText(Path.Combine(WwwRoot(), "guard.js"));
        Assert.DoesNotContain(@"placeholder=""C:\\", guardJs);
        Assert.Contains("t('guard.folderPh')", guardJs);
        Assert.Contains("t('guard.try.folderPh')", guardJs);

        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        Assert.Contains("lang: getLang()", appJs);
        Assert.Contains("syncDesktopWindowState();", appJs);
        Assert.Contains("dotnet run --project src/Decision.Cli --", appJs);

        var i18nJs = File.ReadAllText(Path.Combine(WwwRoot(), "i18n.js"));
        Assert.Contains("[data-non-mac-shortcut]", i18nJs);
        Assert.Contains("'pipe.tplExcelCom': 'Excel (COM / Windows only)'", i18nJs);
        Assert.Contains("'pipe.tplExcelCom': 'Excel (COM / Windows 専用)'", i18nJs);
    }

    [Fact]
    public void WkWebViewFixes_DownloadsUseDelayedRevoke_FilePickersAttachToBody_AndMacDefaultsImageAi()
    {
        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        var askJs = File.ReadAllText(Path.Combine(WwwRoot(), "ask.js"));
        var pipeJs = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));
        var handOverJs = File.ReadAllText(Path.Combine(WwwRoot(), "hand-over.js"));
        var useJs = File.ReadAllText(Path.Combine(WwwRoot(), "use.js"));

        var dl = Regex.Match(appJs, @"function downloadBlob\(blob, filename\)\s*\{[\s\S]*?\n\}");
        Assert.True(dl.Success, "downloadBlob not found in app.js");
        Assert.Contains("document.body.appendChild(a)", dl.Value);
        Assert.Contains("setTimeout(() => URL.revokeObjectURL(url),", dl.Value);

        foreach (var (name, src) in new[] { ("app.js", appJs), ("ask.js", askJs), ("pipeline.js", pipeJs) })
        {
            Assert.False(Regex.IsMatch(src, @"\.click\(\);\s*(?:[a-zA-Z0-9_]+\.remove\(\);\s*)?URL\.revokeObjectURL\("),
                $"{name} must not revoke object URLs synchronously after click().");
        }

        Assert.Contains("const macDefaultAi = hasVisual && !what.imageReadMode && typeof IS_MAC !== 'undefined' && IS_MAC;", askJs);
        Assert.Contains("const imageReadMode = what.imageReadMode || (macDefaultAi ? 'ai' : null);", askJs);

        var handOverPicker = Regex.Match(handOverJs, @"function pickFiles\(onFiles, accept = ''\)\s*\{[\s\S]*?\n  \}");
        Assert.True(handOverPicker.Success, "pickFiles not found in hand-over.js");
        Assert.True(handOverPicker.Value.IndexOf("document.body.appendChild(input);", StringComparison.Ordinal) <
                    handOverPicker.Value.IndexOf("input.click();", StringComparison.Ordinal));
        Assert.Contains("input.remove()", handOverPicker.Value);
        Assert.Contains("input.addEventListener('cancel', cleanup);", handOverPicker.Value);

        var usePicker = Regex.Match(useJs, @"function pickFiles\(\)\s*\{[\s\S]*?\n  \}");
        Assert.True(usePicker.Success, "pickFiles not found in use.js");
        Assert.True(usePicker.Value.IndexOf("document.body.appendChild(el);", StringComparison.Ordinal) <
                    usePicker.Value.IndexOf("el.click();", StringComparison.Ordinal));
        Assert.Contains("el.remove()", usePicker.Value);
        Assert.Contains("el.addEventListener('cancel', cleanup);", usePicker.Value);
    }

    [Fact]
    public void DesktopWindowState_GuardsModalCommands_ComputesPerViewCanSave_AndWatchesModals()
    {
        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));

        Assert.Contains("case 'new-profile': return getTopOpenModal() ? undefined : openNewProfileModal('');", appJs);
        Assert.Contains("case 'new-item': return getTopOpenModal() ? undefined : handleCommand(", appJs);
        Assert.Contains("case 'new-folder': return getTopOpenModal() ? undefined : openCreateFolderModal('', state.sidebarList);", appJs);

        var syncFn = Regex.Match(appJs, @"function syncDesktopWindowState\(\)\s*\{[\s\S]*?\n\}");
        Assert.True(syncFn.Success, "syncDesktopWindowState not found in app.js");
        Assert.Contains("const modalOpen = !!getTopOpenModal();", syncFn.Value);
        Assert.Contains("const profileCanSave = view === 'profile' && !!state.doc && profileDirty;", syncFn.Value);
        Assert.Contains("const pipeCanSave = view === 'pipeline' && !!pipe && !pipe.emptyState", syncFn.Value);
        Assert.Contains("const canSave = !modalOpen && (profileCanSave || pipeCanSave);", syncFn.Value);

        var watchBlock = Regex.Match(appJs, @"const watchModals = \(\) => \{[\s\S]*?\n  \};");
        Assert.True(watchBlock.Success, "watchModals not found in app.js");
        Assert.Contains("new MutationObserver(() => syncDesktopWindowState())", watchBlock.Value);
        Assert.Contains("document.querySelectorAll('.modal-backdrop')", watchBlock.Value);
    }
}

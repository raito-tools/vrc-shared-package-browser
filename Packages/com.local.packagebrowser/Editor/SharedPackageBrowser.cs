using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

public class SharedPackageBrowser : EditorWindow
{
    private const string PrefKeyRootPath = "SharedPackageBrowser_RootPath";
    private const string PrefKeyDownloadsPath = "SharedPackageBrowser_DownloadsPath";
    private const string PrefKeyCardWidth = "SharedPackageBrowser_CardWidth";
    private const string PrefKeySidebarWidth = "SharedPackageBrowser_SidebarWidth";
    private const string CatalogFileName = "_catalog.json";
    private const string ImportDestRoot = "Assets/_SharedImported";

    public static readonly string[] DefaultCategoryFolders =
    {
        "アバター", "服", "メイク", "髪", "ギミック", "ツール"
    };

    private static readonly HashSet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".unitypackage", ".png", ".jpg", ".jpeg", ".psd", ".fbx", ".wav", ".mp3", ".ogg"
    };

    private static readonly string[] CategoryTabs = { "すべて", "Package", "3D (FBX)", "画像 (PNG/PSD)", "音声 (WAV等)" };

    [Serializable]
    public class AssetEntry
    {
        public string relativePath;
        public string fileName;
        public string extension;
        public string folderPath;
        public string thumbnailRelativePath;
        public long fileSize;
    }

    [Serializable]
    public class CatalogData
    {
        public string updatedAt;
        public List<AssetEntry> entries = new List<AssetEntry>();
    }

    private class ZipQueueItem
    {
        public string zipFullPath;
        public string zipFileName;
        public long fileSize;
        public DateTime lastWriteTime;
        public bool selected;
        public int categoryIndex;
        public string subFolder;
    }

    private string rootPath = "";
    private string downloadsPath = "";
    private string searchQuery = "";
    private string selectedFolderFilter = "";
    private string newSubFolderName = "";
    private int selectedCategoryTab = 0;
    private float cardWidth = 175f;
    private float sidebarWidth = 240f;
    private bool isResizingSidebar = false;

    private bool isZipOrganizerMode = false;
    private bool deleteZipAfterExtract = false;
    private string zipSearchQuery = "";
    private List<ZipQueueItem> zipQueue = new List<ZipQueueItem>();
    private Vector2 zipScrollPos;

    private Vector2 leftScrollPos;
    private Vector2 rightScrollPos;

    // インライン編集（その場入力）用ステート
    private string inlineEditMode = ""; // "rename_asset", "rename_folder", "create_subfolder"
    private string inlineEditTarget = "";
    private string inlineEditText = "";
    private bool inlineEditNeedsFocus = false;

    private CatalogData catalog = new CatalogData();
    private List<string> allFolders = new List<string>();
    private HashSet<string> foldersWithChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> expandedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> selectedPaths = new HashSet<string>();
    private HashSet<string> importedHistory = new HashSet<string>();
    private Dictionary<string, Texture2D> thumbnailCache = new Dictionary<string, Texture2D>();

    [MenuItem("Tools/Shared Package Browser")]
    public static void ShowWindow()
    {
        var win = GetWindow<SharedPackageBrowser>("Shared Asset Browser");
        win.minSize = new Vector2(860, 520);
    }

    private void OnEnable()
    {
        rootPath = EditorPrefs.GetString(PrefKeyRootPath, rootPath);
        string defaultDl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        downloadsPath = EditorPrefs.GetString(PrefKeyDownloadsPath, defaultDl);
        cardWidth = EditorPrefs.GetFloat(PrefKeyCardWidth, 175f);
        sidebarWidth = EditorPrefs.GetFloat(PrefKeySidebarWidth, 240f);

        EnsureDefaultCategoryFolders();
        LoadOrBuildCatalog(forceRebuild: false);
    }

    private void OnDisable()
    {
        ClearThumbnailCache();
    }

    private string GetCatalogPath() => Path.Combine(rootPath, CatalogFileName);

    private void EnsureDefaultCategoryFolders()
    {
        if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath)) return;

        foreach (string cat in DefaultCategoryFolders)
        {
            string dir = Path.Combine(rootPath, cat);
            if (!Directory.Exists(dir))
            {
                try { Directory.CreateDirectory(dir); } catch { }
            }
        }
    }

    private void LoadOrBuildCatalog(bool forceRebuild)
    {
        selectedPaths.Clear();
        CancelInlineEdit();
        ClearThumbnailCache();

        if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath))
        {
            catalog = new CatalogData();
            allFolders.Clear();
            foldersWithChildren.Clear();
            expandedFolders.Clear();
            return;
        }

        EnsureDefaultCategoryFolders();

        string catalogPath = GetCatalogPath();
        if (!forceRebuild && File.Exists(catalogPath))
        {
            try
            {
                string json = File.ReadAllText(catalogPath);
                catalog = JsonUtility.FromJson<CatalogData>(json) ?? new CatalogData();
                RebuildFolderTreeFromDiskAndCatalog(resetExpanded: true);
                return;
            }
            catch
            {
                // 破損時は再構築
            }
        }

        BuildAndSaveCatalog();
    }

    private void BuildAndSaveCatalog(bool preserveExpandedState = false)
    {
        EnsureDefaultCategoryFolders();

        var newCatalog = new CatalogData
        {
            updatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        var files = Directory.GetFiles(rootPath, "*.*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Equals(CatalogFileName, StringComparison.OrdinalIgnoreCase))
            .Where(f => SupportedExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f)
            .ToList();

        var dirImages = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext == ".png" || ext == ".jpg" || ext == ".jpeg")
            {
                string dir = Path.GetDirectoryName(f) ?? "";
                if (!dirImages.ContainsKey(dir)) dirImages[dir] = new List<string>();
                dirImages[dir].Add(f);
            }
        }

        foreach (var fullPath in files)
        {
            string relPath = fullPath.Substring(rootPath.Length).TrimStart('\\', '/');
            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            string dirFull = Path.GetDirectoryName(fullPath) ?? "";
            string relDir = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? "";
            string baseName = Path.GetFileNameWithoutExtension(fullPath);

            string thumbRel = "";
            if (ext == ".png" || ext == ".jpg" || ext == ".jpeg")
            {
                thumbRel = relPath;
            }
            else if (dirImages.TryGetValue(dirFull, out var imgs))
            {
                string matched = imgs.FirstOrDefault(img =>
                    Path.GetFileNameWithoutExtension(img).Equals(baseName, StringComparison.OrdinalIgnoreCase))
                    ?? imgs.FirstOrDefault(img =>
                    {
                        string n = Path.GetFileNameWithoutExtension(img).ToLowerInvariant();
                        return n.Contains("thumb") || n.Contains("preview") || n.Contains("icon");
                    })
                    ?? imgs.FirstOrDefault();

                if (!string.IsNullOrEmpty(matched))
                {
                    thumbRel = matched.Substring(rootPath.Length).TrimStart('\\', '/');
                }
            }

            long size = 0;
            try { size = new FileInfo(fullPath).Length; } catch { }

            newCatalog.entries.Add(new AssetEntry
            {
                relativePath = relPath.Replace('\\', '/'),
                fileName = Path.GetFileName(fullPath),
                extension = ext,
                folderPath = relDir,
                thumbnailRelativePath = thumbRel.Replace('\\', '/'),
                fileSize = size
            });
        }

        catalog = newCatalog;
        RebuildFolderTreeFromDiskAndCatalog(resetExpanded: !preserveExpandedState);

        try
        {
            File.WriteAllText(GetCatalogPath(), JsonUtility.ToJson(catalog, true));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SharedPackageBrowser] カタログ保存に失敗: {ex.Message}");
        }
    }

    private void RebuildFolderTreeFromDiskAndCatalog(bool resetExpanded)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foldersWithChildren.Clear();

        if (Directory.Exists(rootPath))
        {
            foreach (string fullDir in Directory.GetDirectories(rootPath, "*", SearchOption.AllDirectories))
            {
                string relDir = fullDir.Substring(rootPath.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (!string.IsNullOrEmpty(relDir))
                {
                    AddFolderPathToTreeSet(relDir, set);
                }
            }
        }

        foreach (var e in catalog.entries)
        {
            if (!string.IsNullOrEmpty(e.folderPath))
            {
                AddFolderPathToTreeSet(e.folderPath, set);
            }
        }

        var priorityOrder = DefaultCategoryFolders
            .Select((name, idx) => new { name, idx })
            .ToDictionary(x => x.name, x => x.idx, StringComparer.OrdinalIgnoreCase);

        allFolders = set.OrderBy(f =>
        {
            string top = f.Split('/')[0];
            return priorityOrder.TryGetValue(top, out int order) ? order : 999;
        })
        .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
        .ToList();

        if (!string.IsNullOrEmpty(selectedFolderFilter) && !set.Contains(selectedFolderFilter))
        {
            selectedFolderFilter = "";
        }

        if (resetExpanded)
        {
            expandedFolders.Clear();
            foreach (var f in allFolders)
            {
                if (!f.Contains("/"))
                {
                    expandedFolders.Add(f);
                }
            }
        }
    }

    private void AddFolderPathToTreeSet(string folderPath, HashSet<string> set)
    {
        string[] parts = folderPath.Split('/');
        string current = "";
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                foldersWithChildren.Add(current);
            }
            current = i == 0 ? parts[i] : current + "/" + parts[i];
            set.Add(current);
        }
    }

    private void ClearThumbnailCache()
    {
        foreach (var tex in thumbnailCache.Values)
        {
            if (tex != null) DestroyImmediate(tex);
        }
        thumbnailCache.Clear();
    }

    private Texture2D GetThumbnail(AssetEntry entry)
    {
        if (string.IsNullOrEmpty(entry.thumbnailRelativePath)) return null;
        if (thumbnailCache.TryGetValue(entry.thumbnailRelativePath, out var cached)) return cached;

        string fullThumbPath = Path.Combine(rootPath, entry.thumbnailRelativePath);
        if (!File.Exists(fullThumbPath))
        {
            thumbnailCache[entry.thumbnailRelativePath] = null;
            return null;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(fullThumbPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (tex.LoadImage(bytes))
            {
                thumbnailCache[entry.thumbnailRelativePath] = tex;
                return tex;
            }
            DestroyImmediate(tex);
        }
        catch { }

        thumbnailCache[entry.thumbnailRelativePath] = null;
        return null;
    }

    private void OnGUI()
    {
        DrawTopToolbar();

        if (!Directory.Exists(rootPath))
        {
            EditorGUILayout.HelpBox("共通フォルダが存在しません。「参照...」から管理用フォルダを指定してください。", MessageType.Warning);
            return;
        }

        if (isZipOrganizerMode)
        {
            DrawZipOrganizerView();
            return;
        }

        float maxSidebar = Mathf.Max(180f, position.width - 320f);
        sidebarWidth = Mathf.Clamp(sidebarWidth, 165f, maxSidebar);

        EditorGUILayout.BeginHorizontal();
        DrawLeftSidebar();
        DrawVerticalSplitter(maxSidebar);
        DrawRightGridArea();
        EditorGUILayout.EndHorizontal();
    }

    private void DrawVerticalSplitter(float maxSidebar)
    {
        Rect splitterRect = GUILayoutUtility.GetRect(6f, 10f, GUILayout.Width(6f), GUILayout.ExpandHeight(true));
        EditorGUIUtility.AddCursorRect(splitterRect, MouseCursor.ResizeHorizontal);

        Rect lineRect = new Rect(splitterRect.x + 2f, splitterRect.y, 2f, splitterRect.height);
        EditorGUI.DrawRect(lineRect, isResizingSidebar ? new Color(0.35f, 0.65f, 1f) : new Color(0.12f, 0.12f, 0.12f));

        Event e = Event.current;
        if (e.type == EventType.MouseDown && e.button == 0 && splitterRect.Contains(e.mousePosition))
        {
            isResizingSidebar = true;
            e.Use();
        }
        else if (e.type == EventType.MouseDrag && isResizingSidebar)
        {
            sidebarWidth = Mathf.Clamp(e.mousePosition.x - 4f, 165f, maxSidebar);
            EditorPrefs.SetFloat(PrefKeySidebarWidth, sidebarWidth);
            e.Use();
            Repaint();
        }
        else if (e.type == EventType.MouseUp && isResizingSidebar)
        {
            isResizingSidebar = false;
            e.Use();
            Repaint();
        }
    }

    private void DrawTopToolbar()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("共通フォルダ:", GUILayout.Width(76));
        string newPath = EditorGUILayout.TextField(rootPath);
        if (newPath != rootPath)
        {
            rootPath = newPath;
            EditorPrefs.SetString(PrefKeyRootPath, rootPath);
            LoadOrBuildCatalog(forceRebuild: false);
        }
        if (GUILayout.Button("参照...", GUILayout.Width(58)))
        {
            string picked = EditorUtility.OpenFolderPanel("共通アセットフォルダを選択", rootPath, "");
            if (!string.IsNullOrEmpty(picked))
            {
                rootPath = picked;
                EditorPrefs.SetString(PrefKeyRootPath, rootPath);
                LoadOrBuildCatalog(forceRebuild: false);
            }
        }

        GUI.backgroundColor = isZipOrganizerMode ? new Color(1f, 0.78f, 0.35f) : new Color(0.55f, 0.85f, 1f);
        string modeBtnLabel = isZipOrganizerMode ? "← アセット一覧へ戻る" : "📥 ダウンロードZIP展開";
        if (GUILayout.Button(modeBtnLabel, GUILayout.Width(155)))
        {
            isZipOrganizerMode = !isZipOrganizerMode;
            CancelInlineEdit();
            if (isZipOrganizerMode)
            {
                ScanDownloadsFolder();
            }
        }
        GUI.backgroundColor = Color.white;

        if (GUILayout.Button("カタログ更新", GUILayout.Width(86)))
        {
            CancelInlineEdit();
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
        }
        EditorGUILayout.EndHorizontal();

        if (isZipOrganizerMode)
        {
            EditorGUILayout.EndVertical();
            return;
        }

        EditorGUILayout.BeginHorizontal();
        selectedCategoryTab = GUILayout.Toolbar(selectedCategoryTab, CategoryTabs, GUILayout.Width(450));

        GUILayout.Space(8);
        EditorGUILayout.LabelField("検索:", GUILayout.Width(34));
        searchQuery = EditorGUILayout.TextField(searchQuery);
        if (GUILayout.Button("×", GUILayout.Width(24)))
        {
            searchQuery = "";
            GUI.FocusControl(null);
        }

        GUILayout.Space(8);
        EditorGUILayout.LabelField("サイズ:", GUILayout.Width(42));
        float newWidth = GUILayout.HorizontalSlider(cardWidth, 130f, 250f, GUILayout.Width(80));
        if (!Mathf.Approximately(newWidth, cardWidth))
        {
            cardWidth = newWidth;
            EditorPrefs.SetFloat(PrefKeyCardWidth, cardWidth);
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = selectedPaths.Count > 0 ? new Color(0.35f, 0.75f, 0.45f) : Color.white;
        GUI.enabled = selectedPaths.Count > 0;
        if (GUILayout.Button($"選択した {selectedPaths.Count} 件をコピー導入", GUILayout.Height(26)))
        {
            var targets = catalog.entries.Where(e => selectedPaths.Contains(e.relativePath)).ToList();
            selectedPaths.Clear();
            ImportEntries(targets);
        }

        GUI.backgroundColor = selectedPaths.Count > 0 ? new Color(0.45f, 0.7f, 1f) : Color.white;
        Rect moveBtnRect = GUILayoutUtility.GetRect(new GUIContent("一括移動 ▾"), GUI.skin.button, GUILayout.Width(96), GUILayout.Height(26));
        if (GUI.Button(moveBtnRect, "一括移動 ▾"))
        {
            var targets = catalog.entries.Where(e => selectedPaths.Contains(e.relativePath)).ToList();
            if (targets.Count > 0)
            {
                PopupWindow.Show(moveBtnRect, new AssetActionPopup(this, targets, targets[0]));
            }
        }
        GUI.enabled = true;
        GUI.backgroundColor = Color.white;

        if (GUILayout.Button("選択解除", GUILayout.Width(72), GUILayout.Height(26)))
        {
            selectedPaths.Clear();
        }

        GUILayout.FlexibleSpace();
        EditorGUILayout.LabelField($"カタログ: {catalog.entries.Count} 件 (右クリックでミニメニュー)", EditorStyles.miniLabel, GUILayout.Width(245));
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.EndVertical();
    }

    // =========================================================================
    // インライン（その場）編集コントロール描画
    // =========================================================================
    public void StartInlineEdit(string mode, string target, string initialText)
    {
        inlineEditMode = mode;
        inlineEditTarget = target;
        inlineEditText = initialText ?? "";
        inlineEditNeedsFocus = true;
        if (mode == "create_subfolder" && !string.IsNullOrEmpty(target))
        {
            expandedFolders.Add(target);
        }
        Repaint();
    }

    public void CancelInlineEdit()
    {
        inlineEditMode = "";
        inlineEditTarget = "";
        inlineEditText = "";
        inlineEditNeedsFocus = false;
    }

    private bool DrawInlineEditBox(Action<string> onCommit)
    {
        bool handled = false;
        EditorGUILayout.BeginHorizontal();
        GUI.SetNextControlName("InlineEditField");
        inlineEditText = EditorGUILayout.TextField(inlineEditText, GUILayout.ExpandWidth(true));

        if (inlineEditNeedsFocus)
        {
            EditorGUI.FocusTextInControl("InlineEditField");
            inlineEditNeedsFocus = false;
        }

        Event e = Event.current;
        if (e.type == EventType.KeyDown && GUI.GetNameOfFocusedControl() == "InlineEditField")
        {
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
            {
                string val = inlineEditText;
                CancelInlineEdit();
                e.Use();
                onCommit?.Invoke(val);
                return true;
            }
            else if (e.keyCode == KeyCode.Escape)
            {
                CancelInlineEdit();
                e.Use();
                Repaint();
                return true;
            }
        }

        GUI.backgroundColor = new Color(0.35f, 0.8f, 0.5f);
        if (GUILayout.Button("✓", GUILayout.Width(22), GUILayout.Height(18)))
        {
            string val = inlineEditText;
            CancelInlineEdit();
            onCommit?.Invoke(val);
            handled = true;
        }
        GUI.backgroundColor = new Color(0.9f, 0.45f, 0.45f);
        if (GUILayout.Button("×", GUILayout.Width(22), GUILayout.Height(18)))
        {
            CancelInlineEdit();
            Repaint();
            handled = true;
        }
        GUI.backgroundColor = Color.white;
        EditorGUILayout.EndHorizontal();
        return handled;
    }

    // =========================================================================
    // ダウンロードZIP カテゴライズ＆自動展開ビュー
    // =========================================================================
    private void ScanDownloadsFolder()
    {
        zipQueue.Clear();
        if (string.IsNullOrEmpty(downloadsPath) || !Directory.Exists(downloadsPath)) return;

        var zipFiles = Directory.GetFiles(downloadsPath, "*.zip", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTime)
            .ToList();

        foreach (var fi in zipFiles)
        {
            int guessedCat = GuessCategoryIndex(fi.Name);
            zipQueue.Add(new ZipQueueItem
            {
                zipFullPath = fi.FullName,
                zipFileName = fi.Name,
                fileSize = fi.Length,
                lastWriteTime = fi.LastWriteTime,
                selected = false,
                categoryIndex = guessedCat,
                subFolder = ""
            });
        }
    }

    private int GuessCategoryIndex(string fileName)
    {
        string lower = fileName.ToLowerInvariant();

        if (lower.Contains("髪") || lower.Contains("hair") || lower.Contains("ポニテ") || lower.Contains("ツインテ") || lower.Contains("ボブ") || lower.Contains("bangs"))
            return 3;
        if (lower.Contains("メイク") || lower.Contains("makeup") || lower.Contains("eye") || lower.Contains("アイテクスチャ") || lower.Contains("ネイル") || lower.Contains("nail") || lower.Contains("skin") || lower.Contains("肌"))
            return 2;
        if (lower.Contains("tool") || lower.Contains("ツール") || lower.Contains("shader") || lower.Contains("シェーダー") || lower.Contains("liltoon") || lower.Contains("modular") || lower.Contains("optimizer") || lower.Contains("vrc"))
            return 5;
        if (lower.Contains("gimmick") || lower.Contains("ギミック") || lower.Contains("particle") || lower.Contains("パーティクル") || lower.Contains("pose") || lower.Contains("ポーズ") || lower.Contains("animation"))
            return 4;
        if (lower.Contains("素体") || lower.Contains("avatar") || lower.Contains("オリジナル3dモデル"))
            return 0;

        return 1;
    }

    private void DrawZipOrganizerView()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.ExpandHeight(true));

        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("DLフォルダ:", GUILayout.Width(76));
        string newDlPath = EditorGUILayout.TextField(downloadsPath);
        if (newDlPath != downloadsPath)
        {
            downloadsPath = newDlPath;
            EditorPrefs.SetString(PrefKeyDownloadsPath, downloadsPath);
            ScanDownloadsFolder();
        }
        if (GUILayout.Button("参照...", GUILayout.Width(58)))
        {
            string picked = EditorUtility.OpenFolderPanel("ダウンロードフォルダを選択", downloadsPath, "");
            if (!string.IsNullOrEmpty(picked))
            {
                downloadsPath = picked;
                EditorPrefs.SetString(PrefKeyDownloadsPath, downloadsPath);
                ScanDownloadsFolder();
            }
        }
        if (GUILayout.Button("再スキャン", GUILayout.Width(82)))
        {
            ScanDownloadsFolder();
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("ZIP検索:", GUILayout.Width(54));
        zipSearchQuery = EditorGUILayout.TextField(zipSearchQuery, GUILayout.Width(220));
        if (GUILayout.Button("×", GUILayout.Width(24)))
        {
            zipSearchQuery = "";
            GUI.FocusControl(null);
        }

        GUILayout.Space(12);
        deleteZipAfterExtract = EditorGUILayout.ToggleLeft("展開後に元のZIPを削除する", deleteZipAfterExtract, GUILayout.Width(185));

        GUILayout.FlexibleSpace();
        if (GUILayout.Button("すべて選択", GUILayout.Width(78)))
        {
            foreach (var item in zipQueue) item.selected = true;
        }
        if (GUILayout.Button("選択解除", GUILayout.Width(72)))
        {
            foreach (var item in zipQueue) item.selected = false;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(4);

        int selectedCount = zipQueue.Count(z => z.selected);
        GUI.backgroundColor = selectedCount > 0 ? new Color(0.35f, 0.8f, 0.5f) : Color.white;
        GUI.enabled = selectedCount > 0;
        if (GUILayout.Button($"選択した {selectedCount} 個のZIPを指定カテゴリへ展開 ＆ カタログ更新", GUILayout.Height(30)))
        {
            ExecuteBatchZipExtract();
        }
        GUI.enabled = true;
        GUI.backgroundColor = Color.white;

        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField("展開先ルール: <共通フォルダ> \\ <カテゴリ> \\ (任意サブフォルダ) \\ <ZIP名フォルダ> \\ に解凍（同名二重フォルダは自動で1階層詰めます）", EditorStyles.miniLabel);

        if (!Directory.Exists(downloadsPath))
        {
            EditorGUILayout.HelpBox("ダウンロードフォルダが見つかりません。「参照...」から指定してください。", MessageType.Warning);
            EditorGUILayout.EndVertical();
            return;
        }

        EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
        GUILayout.Label("選択", GUILayout.Width(36));
        GUILayout.Label("ZIPファイル名", GUILayout.ExpandWidth(true));
        GUILayout.Label("サイズ", GUILayout.Width(65));
        GUILayout.Label("展開先カテゴリ", GUILayout.Width(115));
        GUILayout.Label("サブフォルダ(任意: Sio等)", GUILayout.Width(165));
        GUILayout.Label("単体実行", GUILayout.Width(74));
        EditorGUILayout.EndHorizontal();

        zipScrollPos = EditorGUILayout.BeginScrollView(zipScrollPos);

        string qLower = zipSearchQuery.ToLowerInvariant();
        foreach (var item in zipQueue)
        {
            if (!string.IsNullOrEmpty(qLower) && !item.zipFileName.ToLowerInvariant().Contains(qLower))
                continue;

            GUI.backgroundColor = item.selected ? new Color(0.35f, 0.65f, 1f) : new Color(0.92f, 0.92f, 0.92f);
            EditorGUILayout.BeginHorizontal("box");
            GUI.backgroundColor = Color.white;

            item.selected = EditorGUILayout.Toggle(item.selected, GUILayout.Width(28));
            EditorGUILayout.LabelField(new GUIContent(item.zipFileName, $"{item.zipFileName}\n更新日時: {item.lastWriteTime:yyyy-MM-dd HH:mm}"), GUILayout.ExpandWidth(true));
            EditorGUILayout.LabelField(FormatSize(item.fileSize), EditorStyles.miniLabel, GUILayout.Width(65));

            item.categoryIndex = EditorGUILayout.Popup(item.categoryIndex, DefaultCategoryFolders, GUILayout.Width(110));
            item.subFolder = EditorGUILayout.TextField(item.subFolder, GUILayout.Width(160));

            if (GUILayout.Button("これだけ展開", GUILayout.Width(76)))
            {
                ExtractSingleZipItem(item);
                ScanDownloadsFolder();
                ClearThumbnailCache();
                BuildAndSaveCatalog(preserveExpandedState: true);
                GUIUtility.ExitGUI();
            }

            EditorGUILayout.EndHorizontal();
        }

        if (zipQueue.Count == 0)
        {
            EditorGUILayout.HelpBox("ダウンロードフォルダ直下に .zip ファイルが見つかりませんでした。", MessageType.Info);
        }

        EditorGUILayout.EndScrollView();
        EditorGUILayout.EndVertical();
    }

    private void ExecuteBatchZipExtract()
    {
        var targets = zipQueue.Where(z => z.selected).ToList();
        int successCount = 0;

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var item = targets[i];
                EditorUtility.DisplayProgressBar("ZIP一括展開中...", $"{item.zipFileName} ({i + 1}/{targets.Count})", (float)i / targets.Count);
                if (ExtractSingleZipItem(item))
                {
                    successCount++;
                }
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        ScanDownloadsFolder();
        ClearThumbnailCache();
        BuildAndSaveCatalog(preserveExpandedState: true);
        Debug.Log($"[SharedPackageBrowser] {successCount} / {targets.Count} 件のZIP展開とカタログ更新が完了しました。");
    }

    private bool ExtractSingleZipItem(ZipQueueItem item)
    {
        if (!File.Exists(item.zipFullPath)) return false;

        string categoryName = DefaultCategoryFolders[Mathf.Clamp(item.categoryIndex, 0, DefaultCategoryFolders.Length - 1)];
        string destBase = Path.Combine(rootPath, categoryName);

        string cleanSub = SanitizeRelativeSubPath(item.subFolder);
        if (!string.IsNullOrEmpty(cleanSub))
        {
            destBase = Path.Combine(destBase, cleanSub);
        }

        string zipFolderName = SanitizeFileName(Path.GetFileNameWithoutExtension(item.zipFileName));
        string finalDestDir = Path.Combine(destBase, zipFolderName);

        try
        {
            Directory.CreateDirectory(finalDestDir);
            ExtractZipWithJapaneseEncoding(item.zipFullPath, finalDestDir);
            FlattenDuplicateSubFolder(finalDestDir);

            if (deleteZipAfterExtract)
            {
                File.Delete(item.zipFullPath);
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SharedPackageBrowser] ZIP展開エラー ({item.zipFileName}): {ex.Message}");
            return false;
        }
    }

    private void FlattenDuplicateSubFolder(string targetDir)
    {
        if (!Directory.Exists(targetDir)) return;

        while (true)
        {
            string[] files = Directory.GetFiles(targetDir);
            string[] subDirs = Directory.GetDirectories(targetDir);

            if (files.Length != 0 || subDirs.Length != 1)
                break;

            string onlySubDir = subDirs[0];
            string parentName = Path.GetFileName(targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string childName = Path.GetFileName(onlySubDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (!string.Equals(parentName, childName, StringComparison.OrdinalIgnoreCase))
                break;

            string tempDir = Path.Combine(targetDir, "__temp_flatten_" + Guid.NewGuid().ToString("N"));
            Directory.Move(onlySubDir, tempDir);

            foreach (string innerDir in Directory.GetDirectories(tempDir))
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(innerDir));
                if (!Directory.Exists(dest))
                {
                    Directory.Move(innerDir, dest);
                }
            }

            foreach (string innerFile in Directory.GetFiles(tempDir))
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(innerFile));
                if (!File.Exists(dest))
                {
                    File.Move(innerFile, dest);
                }
            }

            Directory.Delete(tempDir, recursive: true);
        }
    }

    private void ExtractZipWithJapaneseEncoding(string zipPath, string destinationDirectory)
    {
        Encoding encoding;
        try
        {
            encoding = Encoding.GetEncoding(932);
        }
        catch
        {
            encoding = Encoding.UTF8;
        }

        string fullDestRoot = Path.GetFullPath(destinationDirectory);
        if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
        {
            fullDestRoot += Path.DirectorySeparatorChar;
        }

        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Read, encoding))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.FullName)) continue;

                string normalizedEntry = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                string destPath = Path.GetFullPath(Path.Combine(fullDestRoot, normalizedEntry));

                if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                {
                    Directory.CreateDirectory(destPath);
                }
                else
                {
                    string parentDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }
        }
    }

    private string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "Extracted";
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c.ToString(), "");
        }
        return name.Trim();
    }

    private string SanitizeRelativeSubPath(string sub)
    {
        if (string.IsNullOrWhiteSpace(sub)) return "";
        var parts = sub.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeFileName)
            .Where(p => !string.IsNullOrEmpty(p) && p != "." && p != "..");
        return string.Join(Path.DirectorySeparatorChar.ToString(), parts);
    }

    // =========================================================================
    // メインのアセットブラウザビュー（ミニ操作カード＋インライン編集対応）
    // =========================================================================
    public List<string> GetAllFolders() => allFolders;

    private void DrawLeftSidebar()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Width(sidebarWidth), GUILayout.ExpandHeight(true));

        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("カテゴリ・階層", EditorStyles.boldLabel, GUILayout.MinWidth(60));
        if (GUILayout.Button("全展開", EditorStyles.miniButtonLeft, GUILayout.Width(44)))
        {
            expandedFolders = new HashSet<string>(allFolders, StringComparer.OrdinalIgnoreCase);
        }
        if (GUILayout.Button("全折畳", EditorStyles.miniButtonRight, GUILayout.Width(44)))
        {
            expandedFolders.Clear();
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(2);

        leftScrollPos = EditorGUILayout.BeginScrollView(leftScrollPos);

        var leftBtnStyle = new GUIStyle(EditorStyles.miniButton)
        {
            alignment = TextAnchor.MiddleLeft,
            padding = new RectOffset(6, 4, 2, 2),
            clipping = TextClipping.Clip
        };

        bool isAllActive = string.IsNullOrEmpty(selectedFolderFilter);
        GUI.backgroundColor = isAllActive ? new Color(0.35f, 0.6f, 0.95f) : Color.white;
        if (GUILayout.Button("📁 すべて表示", leftBtnStyle))
        {
            selectedFolderFilter = "";
        }
        GUI.backgroundColor = Color.white;

        foreach (string folder in allFolders)
        {
            if (!IsFolderVisibleInTree(folder)) continue;

            int depth = folder.Count(c => c == '/');
            string label = folder.Split('/').Last();
            bool hasChildren = foldersWithChildren.Contains(folder);
            bool isExpanded = expandedFolders.Contains(folder);
            bool isActive = string.Equals(selectedFolderFilter, folder, StringComparison.OrdinalIgnoreCase);

            Rect rowRect = EditorGUILayout.BeginHorizontal();
            if (depth > 0) GUILayout.Space(depth * 14f);

            if (hasChildren)
            {
                string arrow = isExpanded ? "▼" : "▶";
                if (GUILayout.Button(arrow, EditorStyles.label, GUILayout.Width(16f)))
                {
                    if (isExpanded) expandedFolders.Remove(folder);
                    else expandedFolders.Add(folder);
                }
            }
            else
            {
                GUILayout.Space(16f);
            }

            if (inlineEditMode == "rename_folder" && string.Equals(inlineEditTarget, folder, StringComparison.OrdinalIgnoreCase))
            {
                if (DrawInlineEditBox(newName =>
                {
                    RenameFolder(folder, newName);
                    GUIUtility.ExitGUI();
                }))
                {
                    EditorGUILayout.EndHorizontal();
                    break;
                }
            }
            else
            {
                GUI.backgroundColor = isActive ? new Color(0.35f, 0.6f, 0.95f) : Color.white;
                if (GUILayout.Button(new GUIContent(label, folder), leftBtnStyle, GUILayout.ExpandWidth(true)))
                {
                    selectedFolderFilter = folder;
                }
                GUI.backgroundColor = Color.white;
            }

            EditorGUILayout.EndHorizontal();

            // サブフォルダその場新規作成入力ボックス
            if (inlineEditMode == "create_subfolder" && string.Equals(inlineEditTarget, folder, StringComparison.OrdinalIgnoreCase))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space((depth + 1) * 14f + 16f);
                if (DrawInlineEditBox(newSub =>
                {
                    CreateSubFolderInTarget(folder, newSub);
                    GUIUtility.ExitGUI();
                }))
                {
                    EditorGUILayout.EndHorizontal();
                    break;
                }
                EditorGUILayout.EndHorizontal();
            }

            // フォルダ行の右クリックでミニ操作カード表示
            if (Event.current.type == EventType.ContextClick && rowRect.Contains(Event.current.mousePosition))
            {
                selectedFolderFilter = folder;
                PopupWindow.Show(new Rect(Event.current.mousePosition, Vector2.zero), new FolderActionPopup(this, folder));
                Event.current.Use();
            }
        }

        EditorGUILayout.EndScrollView();

        // 下部フォルダ操作パネル
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        string targetDisplay = string.IsNullOrEmpty(selectedFolderFilter) ? "ルート (Assets)" : selectedFolderFilter;
        EditorGUILayout.LabelField($"選択中: {targetDisplay}", EditorStyles.miniLabel);

        EditorGUILayout.BeginHorizontal();
        newSubFolderName = EditorGUILayout.TextField(newSubFolderName);
        if (GUILayout.Button("追加", GUILayout.Width(46)))
        {
            CreateSubFolderInTarget(selectedFolderFilter, newSubFolderName);
            newSubFolderName = "";
            GUI.FocusControl(null);
        }

        GUI.enabled = !string.IsNullOrEmpty(selectedFolderFilter);
        GUI.backgroundColor = !string.IsNullOrEmpty(selectedFolderFilter) ? new Color(0.95f, 0.45f, 0.45f) : Color.white;
        if (GUILayout.Button("削除", GUILayout.Width(46)))
        {
            DeleteFolderWithConfirmation(selectedFolderFilter);
        }
        GUI.backgroundColor = Color.white;
        GUI.enabled = true;
        EditorGUILayout.EndHorizontal();

        if (GUILayout.Button("エクスプローラーで開く", GUILayout.Height(22)))
        {
            OpenFolderInExplorer(selectedFolderFilter);
        }
        EditorGUILayout.EndVertical();

        EditorGUILayout.EndVertical();
    }

    public void CreateSubFolderInTarget(string parentRelPath, string rawName)
    {
        string trimmed = SanitizeFileName(rawName);
        if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(rootPath)) return;

        string baseDir = string.IsNullOrEmpty(parentRelPath)
            ? rootPath
            : Path.Combine(rootPath, parentRelPath);

        string newDir = Path.Combine(baseDir, trimmed);
        if (!Directory.Exists(newDir))
        {
            Directory.CreateDirectory(newDir);
        }

        if (!string.IsNullOrEmpty(parentRelPath))
        {
            expandedFolders.Add(parentRelPath);
        }

        RebuildFolderTreeFromDiskAndCatalog(resetExpanded: false);
        Repaint();
    }

    public void RenameFolder(string folderRelPath, string rawNewName)
    {
        string newName = SanitizeFileName(rawNewName);
        if (string.IsNullOrEmpty(newName)) return;

        string srcFull = Path.Combine(rootPath, folderRelPath);
        if (!Directory.Exists(srcFull)) return;

        string parentDir = Path.GetDirectoryName(srcFull);
        string destFull = Path.Combine(parentDir ?? rootPath, newName);

        if (string.Equals(srcFull, destFull, StringComparison.OrdinalIgnoreCase)) return;
        if (Directory.Exists(destFull))
        {
            EditorUtility.DisplayDialog("エラー", $"同じ名前のフォルダ「{newName}」がすでに存在します。", "OK");
            return;
        }

        try
        {
            Directory.Move(srcFull, destFull);
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
            Repaint();
        }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("エラー", $"フォルダ名を変更できませんでした:\n{ex.Message}", "OK");
        }
    }

    public void MoveFolderToDestination(string srcFolderRelPath, string destParentRelPath)
    {
        string srcFull = Path.Combine(rootPath, srcFolderRelPath);
        if (!Directory.Exists(srcFull)) return;

        string destBase = string.IsNullOrEmpty(destParentRelPath) ? rootPath : Path.Combine(rootPath, destParentRelPath);
        string folderName = Path.GetFileName(srcFull);
        string destFull = Path.Combine(destBase, folderName);

        if (string.Equals(Path.GetFullPath(srcFull), Path.GetFullPath(destFull), StringComparison.OrdinalIgnoreCase))
            return;

        if (Directory.Exists(destFull))
        {
            EditorUtility.DisplayDialog("移動エラー", $"移動先に同名フォルダ「{folderName}」がすでに存在します。", "OK");
            return;
        }

        try
        {
            Directory.Move(srcFull, destFull);
            if (!string.IsNullOrEmpty(destParentRelPath))
            {
                expandedFolders.Add(destParentRelPath);
            }
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
            Repaint();
        }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("移動エラー", $"フォルダを移動できませんでした:\n{ex.Message}", "OK");
        }
    }

    public void DeleteFolderWithConfirmation(string folderRelPath)
    {
        if (string.IsNullOrEmpty(folderRelPath)) return;

        string fullPath = Path.Combine(rootPath, folderRelPath);
        if (!Directory.Exists(fullPath)) return;

        bool isDefaultRoot = DefaultCategoryFolders.Any(c => c.Equals(folderRelPath, StringComparison.OrdinalIgnoreCase));
        if (isDefaultRoot)
        {
            EditorUtility.DisplayDialog("削除できません", $"「{folderRelPath}」は基本カテゴリフォルダのため削除できません。\n中のサブフォルダやファイルを選択して削除してください。", "OK");
            return;
        }

        int fileCount = Directory.GetFiles(fullPath, "*", SearchOption.AllDirectories).Length;
        string msg = fileCount > 0
            ? $"フォルダ「{folderRelPath}」とその中のファイル {fileCount} 個を完全に削除しますか？\n（この操作は元に戻せません）"
            : $"空のフォルダ「{folderRelPath}」を削除しますか？";

        if (!EditorUtility.DisplayDialog("フォルダ削除の確認", msg, "削除する", "キャンセル"))
            return;

        try
        {
            Directory.Delete(fullPath, recursive: true);
            if (string.Equals(selectedFolderFilter, folderRelPath, StringComparison.OrdinalIgnoreCase) ||
                selectedFolderFilter.StartsWith(folderRelPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                selectedFolderFilter = "";
            }
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
            Repaint();
        }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("削除エラー", $"フォルダを削除できませんでした:\n{ex.Message}", "OK");
        }
    }

    public void OpenFolderInExplorer(string folderRelPath)
    {
        if (!Directory.Exists(rootPath)) return;

        string targetDir = string.IsNullOrEmpty(folderRelPath)
            ? rootPath
            : Path.Combine(rootPath, folderRelPath);

        if (!Directory.Exists(targetDir)) targetDir = rootPath;

        try
        {
            Process.Start("explorer.exe", $"\"{targetDir}\"");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SharedPackageBrowser] フォルダを開けませんでした: {ex.Message}");
        }
    }

    public void RevealAssetInExplorer(AssetEntry entry)
    {
        string fullPath = Path.Combine(rootPath, entry.relativePath);
        if (File.Exists(fullPath))
        {
            Process.Start("explorer.exe", $"/select,\"{fullPath}\"");
        }
    }

    private bool IsFolderVisibleInTree(string folderPath)
    {
        int slashIdx = folderPath.LastIndexOf('/');
        while (slashIdx > 0)
        {
            string parent = folderPath.Substring(0, slashIdx);
            if (!expandedFolders.Contains(parent))
            {
                return false;
            }
            slashIdx = parent.LastIndexOf('/');
        }
        return true;
    }

    private void DrawRightGridArea()
    {
        var filtered = FilterEntries();

        EditorGUILayout.BeginVertical(GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
        rightScrollPos = EditorGUILayout.BeginScrollView(rightScrollPos);

        if (filtered.Count == 0)
        {
            EditorGUILayout.HelpBox("このフォルダにはまだアセットがありません。右上の「📥 ダウンロードZIP展開」からZIPを取り込むか、別フォルダから移動してください。", MessageType.Info);
        }
        else
        {
            float viewWidth = Mathf.Max(280f, position.width - sidebarWidth - 36f);
            int columns = Mathf.Max(1, Mathf.FloorToInt(viewWidth / (cardWidth + 10f)));
            float cardHeight = cardWidth + 68f;

            for (int i = 0; i < filtered.Count; i += columns)
            {
                EditorGUILayout.BeginHorizontal();
                for (int c = 0; c < columns && (i + c) < filtered.Count; c++)
                {
                    DrawAssetCard(filtered[i + c], cardWidth, cardHeight);
                }
                EditorGUILayout.EndHorizontal();
            }
        }

        EditorGUILayout.EndScrollView();
        EditorGUILayout.EndVertical();
    }

    private void DrawAssetCard(AssetEntry entry, float width, float height)
    {
        bool isSelected = selectedPaths.Contains(entry.relativePath);
        bool isImported = IsAlreadyImported(entry);

        GUI.backgroundColor = isSelected ? new Color(0.35f, 0.65f, 1f) : new Color(0.88f, 0.88f, 0.88f);
        Rect cardRect = EditorGUILayout.BeginVertical("box", GUILayout.Width(width), GUILayout.Height(height));
        GUI.backgroundColor = Color.white;

        EditorGUILayout.BeginHorizontal();
        bool nextSelected = EditorGUILayout.Toggle(isSelected, GUILayout.Width(16));
        if (nextSelected != isSelected)
        {
            if (nextSelected) selectedPaths.Add(entry.relativePath);
            else selectedPaths.Remove(entry.relativePath);
        }

        GUI.contentColor = GetBadgeColor(entry.extension);
        EditorGUILayout.LabelField(GetShortBadgeLabel(entry.extension), EditorStyles.boldLabel, GUILayout.Width(width - 68f));
        GUI.contentColor = Color.white;

        if (isImported)
        {
            GUI.contentColor = new Color(0.4f, 0.95f, 0.5f);
            EditorGUILayout.LabelField("済", EditorStyles.boldLabel, GUILayout.Width(20));
            GUI.contentColor = Color.white;
        }
        EditorGUILayout.EndHorizontal();

        float thumbSize = width - 16f;
        Rect thumbRect = GUILayoutUtility.GetRect(thumbSize, thumbSize - 18f, GUILayout.ExpandWidth(false));
        EditorGUI.DrawRect(thumbRect, new Color(0.16f, 0.16f, 0.18f));

        Texture2D thumb = GetThumbnail(entry);
        if (thumb != null)
        {
            GUI.DrawTexture(thumbRect, thumb, ScaleMode.ScaleToFit);
        }
        else
        {
            var centerStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 14
            };
            GUI.contentColor = GetBadgeColor(entry.extension);
            GUI.Label(thumbRect, GetShortBadgeLabel(entry.extension), centerStyle);
            GUI.contentColor = Color.white;
        }

        if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && thumbRect.Contains(Event.current.mousePosition))
        {
            if (isSelected) selectedPaths.Remove(entry.relativePath);
            else selectedPaths.Add(entry.relativePath);
            Event.current.Use();
            Repaint();
        }

        // ファイル名表示 または その場（インライン）リネーム入力
        if (inlineEditMode == "rename_asset" && string.Equals(inlineEditTarget, entry.relativePath, StringComparison.OrdinalIgnoreCase))
        {
            if (DrawInlineEditBox(newBaseName =>
            {
                RenameAssetFile(entry, newBaseName);
                GUIUtility.ExitGUI();
            }))
            {
                EditorGUILayout.EndVertical();
                return;
            }
        }
        else
        {
            var nameStyle = new GUIStyle(EditorStyles.label) { clipping = TextClipping.Clip };
            EditorGUILayout.LabelField(new GUIContent(entry.fileName, entry.relativePath), nameStyle);
        }

        EditorGUILayout.LabelField($"{entry.folderPath} ({FormatSize(entry.fileSize)})", EditorStyles.miniLabel);

        if (GUILayout.Button("コピー導入", GUILayout.Height(20)))
        {
            ImportEntries(new List<AssetEntry> { entry });
        }

        EditorGUILayout.EndVertical();

        // カード全体の右クリックでミニ操作カードを表示
        if (Event.current.type == EventType.ContextClick && cardRect.Contains(Event.current.mousePosition))
        {
            List<AssetEntry> targets;
            if (selectedPaths.Contains(entry.relativePath) && selectedPaths.Count > 1)
            {
                targets = catalog.entries.Where(e => selectedPaths.Contains(e.relativePath)).ToList();
            }
            else
            {
                targets = new List<AssetEntry> { entry };
            }

            PopupWindow.Show(new Rect(Event.current.mousePosition, Vector2.zero), new AssetActionPopup(this, targets, entry));
            Event.current.Use();
        }
    }

    public void MoveEntriesToFolder(List<AssetEntry> targets, string destRelFolder)
    {
        string destBase = string.IsNullOrEmpty(destRelFolder) ? rootPath : Path.Combine(rootPath, destRelFolder);
        if (!Directory.Exists(destBase))
        {
            Directory.CreateDirectory(destBase);
        }

        int movedCount = 0;
        foreach (var entry in targets)
        {
            string srcFull = Path.Combine(rootPath, entry.relativePath);
            if (!File.Exists(srcFull)) continue;

            string destFull = Path.Combine(destBase, entry.fileName);
            if (string.Equals(Path.GetFullPath(srcFull), Path.GetFullPath(destFull), StringComparison.OrdinalIgnoreCase))
                continue;

            if (File.Exists(destFull))
            {
                Debug.LogWarning($"[SharedPackageBrowser] 移動先に同名ファイルが既に存在するためスキップしました: {entry.fileName}");
                continue;
            }

            try
            {
                File.Move(srcFull, destFull);
                movedCount++;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[SharedPackageBrowser] ファイル移動エラー ({entry.fileName}): {ex.Message}");
            }
        }

        if (movedCount > 0)
        {
            selectedPaths.Clear();
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
            Repaint();
        }
    }

    public void RenameAssetFile(AssetEntry entry, string rawNewBaseName)
    {
        string newBase = SanitizeFileName(rawNewBaseName);
        if (string.IsNullOrEmpty(newBase)) return;

        string srcFull = Path.Combine(rootPath, entry.relativePath);
        if (!File.Exists(srcFull)) return;

        string dir = Path.GetDirectoryName(srcFull) ?? rootPath;
        string newFileName = newBase + entry.extension;
        string destFull = Path.Combine(dir, newFileName);

        if (string.Equals(srcFull, destFull, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(destFull))
        {
            EditorUtility.DisplayDialog("エラー", $"同じ名前のファイル「{newFileName}」がすでに存在します。", "OK");
            return;
        }

        try
        {
            File.Move(srcFull, destFull);
            selectedPaths.Clear();
            ClearThumbnailCache();
            BuildAndSaveCatalog(preserveExpandedState: true);
            Repaint();
        }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("エラー", $"ファイル名を変更できませんでした:\n{ex.Message}", "OK");
        }
    }

    public void DeleteEntriesWithConfirmation(List<AssetEntry> targets)
    {
        if (targets == null || targets.Count == 0) return;

        string msg = targets.Count == 1
            ? $"共通フォルダから「{targets[0].fileName}」を完全に削除しますか？\n（この操作は元に戻せません）"
            : $"選択した {targets.Count} 件のファイルを共通フォルダから完全に削除しますか？\n（この操作は元に戻せません）";

        if (!EditorUtility.DisplayDialog("ファイル削除の確認", msg, "削除する", "キャンセル"))
            return;

        foreach (var entry in targets)
        {
            string fullPath = Path.Combine(rootPath, entry.relativePath);
            if (File.Exists(fullPath))
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        selectedPaths.Clear();
        ClearThumbnailCache();
        BuildAndSaveCatalog(preserveExpandedState: true);
        Repaint();
    }

    private List<AssetEntry> FilterEntries()
    {
        string q = searchQuery.ToLowerInvariant();
        return catalog.entries.Where(e =>
        {
            if (!string.IsNullOrEmpty(selectedFolderFilter))
            {
                if (!e.folderPath.Equals(selectedFolderFilter, StringComparison.OrdinalIgnoreCase) &&
                    !e.folderPath.StartsWith(selectedFolderFilter + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (selectedCategoryTab == 1 && e.extension != ".unitypackage") return false;
            if (selectedCategoryTab == 2 && e.extension != ".fbx") return false;
            if (selectedCategoryTab == 3 && e.extension != ".png" && e.extension != ".jpg" && e.extension != ".jpeg" && e.extension != ".psd") return false;
            if (selectedCategoryTab == 4 && e.extension != ".wav" && e.extension != ".mp3" && e.extension != ".ogg") return false;

            if (!string.IsNullOrEmpty(q) && !e.relativePath.ToLowerInvariant().Contains(q))
            {
                return false;
            }

            return true;
        }).ToList();
    }

    public void ImportEntries(List<AssetEntry> targets)
    {
        bool needRefresh = false;

        foreach (var entry in targets)
        {
            string srcFullPath = Path.Combine(rootPath, entry.relativePath);
            if (!File.Exists(srcFullPath)) continue;

            if (entry.extension == ".unitypackage")
            {
                AssetDatabase.ImportPackage(srcFullPath, false);
                importedHistory.Add(entry.relativePath);
            }
            else
            {
                string destRelPath = Path.Combine(ImportDestRoot, entry.relativePath).Replace('\\', '/');
                string destDir = Path.GetDirectoryName(destRelPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                File.Copy(srcFullPath, destRelPath, overwrite: true);
                importedHistory.Add(entry.relativePath);
                needRefresh = true;
            }
        }

        if (needRefresh)
        {
            AssetDatabase.Refresh();
        }
    }

    private bool IsAlreadyImported(AssetEntry entry)
    {
        if (importedHistory.Contains(entry.relativePath)) return true;
        if (entry.extension != ".unitypackage")
        {
            string destRelPath = Path.Combine(ImportDestRoot, entry.relativePath).Replace('\\', '/');
            return File.Exists(destRelPath);
        }
        return false;
    }

    private string GetShortBadgeLabel(string ext)
    {
        if (ext == ".unitypackage") return "PKG";
        return ext.TrimStart('.').ToUpperInvariant();
    }

    private Color GetBadgeColor(string ext)
    {
        switch (ext)
        {
            case ".unitypackage": return new Color(0.45f, 0.85f, 1f);
            case ".fbx": return new Color(1f, 0.75f, 0.35f);
            case ".png":
            case ".jpg":
            case ".jpeg":
            case ".psd": return new Color(0.55f, 0.95f, 0.65f);
            case ".wav":
            case ".mp3":
            case ".ogg": return new Color(0.95f, 0.6f, 0.95f);
            default: return Color.white;
        }
    }

    private string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024f * 1024f):F1}MB";
        if (bytes >= 1024) return $"{bytes / 1024f:F0}KB";
        return $"{bytes}B";
    }
}

// =============================================================================
// アセットカード右クリック用 ミニ操作カード (PopupWindow)
// =============================================================================
public class AssetActionPopup : PopupWindowContent
{
    private readonly SharedPackageBrowser browser;
    private readonly List<SharedPackageBrowser.AssetEntry> targets;
    private readonly SharedPackageBrowser.AssetEntry primaryEntry;
    private bool moveParentFolder = false;
    private int selectedFolderIdx = 0;
    private readonly List<string> folderList;

    public AssetActionPopup(SharedPackageBrowser browser, List<SharedPackageBrowser.AssetEntry> targets, SharedPackageBrowser.AssetEntry primaryEntry)
    {
        this.browser = browser;
        this.targets = targets;
        this.primaryEntry = primaryEntry;
        this.folderList = browser.GetAllFolders().ToList();
        if (this.folderList.Count == 0)
        {
            this.folderList.AddRange(SharedPackageBrowser.DefaultCategoryFolders);
        }
    }

    private bool CanMoveParentFolder()
    {
        return targets.Count == 1 &&
               !string.IsNullOrEmpty(primaryEntry.folderPath) &&
               primaryEntry.folderPath.Contains("/");
    }

    public override Vector2 GetWindowSize()
    {
        float height = CanMoveParentFolder() ? 225f : 202f;
        return new Vector2(246f, height);
    }

    public override void OnGUI(Rect rect)
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

        string headerTitle = targets.Count > 1
            ? $"選択中の {targets.Count} 件を操作"
            : primaryEntry.fileName;
        EditorGUILayout.LabelField(headerTitle, EditorStyles.boldLabel);

        // クイック操作バー
        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = new Color(0.35f, 0.78f, 0.48f);
        if (GUILayout.Button("コピー導入", GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.ImportEntries(targets);
            return;
        }
        GUI.backgroundColor = Color.white;

        if (targets.Count == 1 && GUILayout.Button("名前変更", GUILayout.Width(64), GUILayout.Height(24)))
        {
            string baseName = Path.GetFileNameWithoutExtension(primaryEntry.fileName);
            editorWindow.Close();
            browser.StartInlineEdit("rename_asset", primaryEntry.relativePath, baseName);
            return;
        }

        if (GUILayout.Button("Explorer", GUILayout.Width(62), GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.RevealAssetInExplorer(primaryEntry);
            return;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(4);

        // ワンクリックカテゴリ移動（3×2グリッド）
        EditorGUILayout.LabelField("ワンクリック移動:", EditorStyles.miniLabel);

        if (CanMoveParentFolder())
        {
            string parentName = primaryEntry.folderPath.Split('/').Last();
            moveParentFolder = EditorGUILayout.ToggleLeft($"親フォルダ「{parentName}」ごと移動", moveParentFolder);
        }

        string[] cats = SharedPackageBrowser.DefaultCategoryFolders;
        for (int row = 0; row < 2; row++)
        {
            EditorGUILayout.BeginHorizontal();
            for (int col = 0; col < 3; col++)
            {
                int idx = row * 3 + col;
                if (idx >= cats.Length) break;
                string cat = cats[idx];

                GUI.backgroundColor = new Color(0.55f, 0.8f, 1f);
                if (GUILayout.Button(cat, GUILayout.Height(24)))
                {
                    editorWindow.Close();
                    ExecuteMove(cat);
                    return;
                }
                GUI.backgroundColor = Color.white;
            }
            EditorGUILayout.EndHorizontal();
        }

        EditorGUILayout.Space(4);

        // サブフォルダ指定移動（ドロップダウン）
        EditorGUILayout.BeginHorizontal();
        selectedFolderIdx = Mathf.Clamp(selectedFolderIdx, 0, folderList.Count - 1);
        selectedFolderIdx = EditorGUILayout.Popup(selectedFolderIdx, folderList.ToArray(), GUILayout.ExpandWidth(true));
        if (GUILayout.Button("移動", GUILayout.Width(44), GUILayout.Height(19)))
        {
            string dest = folderList[selectedFolderIdx];
            editorWindow.Close();
            ExecuteMove(dest);
            return;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(4);

        // 削除ボタン
        GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
        if (GUILayout.Button("共通フォルダから削除...", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.DeleteEntriesWithConfirmation(targets);
            return;
        }
        GUI.backgroundColor = Color.white;

        EditorGUILayout.EndVertical();
    }

    private void ExecuteMove(string destinationFolder)
    {
        if (moveParentFolder && CanMoveParentFolder())
        {
            browser.MoveFolderToDestination(primaryEntry.folderPath, destinationFolder);
        }
        else
        {
            browser.MoveEntriesToFolder(targets, destinationFolder);
        }
    }
}

// =============================================================================
// 左フォルダツリー右クリック用 ミニ操作カード (PopupWindow)
// =============================================================================
public class FolderActionPopup : PopupWindowContent
{
    private readonly SharedPackageBrowser browser;
    private readonly string folderRelPath;
    private readonly bool isDefaultRoot;
    private int selectedDestIdx = 0;
    private readonly List<string> moveCandidates;

    public FolderActionPopup(SharedPackageBrowser browser, string folderRelPath)
    {
        this.browser = browser;
        this.folderRelPath = folderRelPath;
        this.isDefaultRoot = SharedPackageBrowser.DefaultCategoryFolders
            .Any(c => c.Equals(folderRelPath, StringComparison.OrdinalIgnoreCase));

        this.moveCandidates = browser.GetAllFolders()
            .Where(f => !f.Equals(folderRelPath, StringComparison.OrdinalIgnoreCase) &&
                        !f.StartsWith(folderRelPath + "/", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public override Vector2 GetWindowSize()
    {
        return new Vector2(236f, isDefaultRoot ? 112f : 196f);
    }

    public override void OnGUI(Rect rect)
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

        string shortName = folderRelPath.Split('/').Last();
        EditorGUILayout.LabelField($"📁 {shortName}", EditorStyles.boldLabel);

        // クイックアクション
        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = new Color(0.45f, 0.85f, 0.55f);
        if (GUILayout.Button("+ サブフォルダ", GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.StartInlineEdit("create_subfolder", folderRelPath, "");
            return;
        }
        GUI.backgroundColor = Color.white;

        if (!isDefaultRoot && GUILayout.Button("名前変更", GUILayout.Width(64), GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.StartInlineEdit("rename_folder", folderRelPath, shortName);
            return;
        }

        if (GUILayout.Button("Explorer", GUILayout.Width(62), GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.OpenFolderInExplorer(folderRelPath);
            return;
        }
        EditorGUILayout.EndHorizontal();

        if (!isDefaultRoot)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("別カテゴリへワンクリック移動:", EditorStyles.miniLabel);

            string[] cats = SharedPackageBrowser.DefaultCategoryFolders;
            for (int row = 0; row < 2; row++)
            {
                EditorGUILayout.BeginHorizontal();
                for (int col = 0; col < 3; col++)
                {
                    int idx = row * 3 + col;
                    if (idx >= cats.Length) break;
                    string cat = cats[idx];

                    GUI.backgroundColor = new Color(0.55f, 0.8f, 1f);
                    if (GUILayout.Button(cat, GUILayout.Height(22)))
                    {
                        editorWindow.Close();
                        browser.MoveFolderToDestination(folderRelPath, cat);
                        return;
                    }
                    GUI.backgroundColor = Color.white;
                }
                EditorGUILayout.EndHorizontal();
            }

            if (moveCandidates.Count > 0)
            {
                EditorGUILayout.Space(2);
                EditorGUILayout.BeginHorizontal();
                selectedDestIdx = Mathf.Clamp(selectedDestIdx, 0, moveCandidates.Count - 1);
                selectedDestIdx = EditorGUILayout.Popup(selectedDestIdx, moveCandidates.ToArray(), GUILayout.ExpandWidth(true));
                if (GUILayout.Button("移動", GUILayout.Width(42), GUILayout.Height(19)))
                {
                    string dest = moveCandidates[selectedDestIdx];
                    editorWindow.Close();
                    browser.MoveFolderToDestination(folderRelPath, dest);
                    return;
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.Space(4);
            GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
            if (GUILayout.Button("フォルダを削除...", GUILayout.Height(22)))
            {
                editorWindow.Close();
                browser.DeleteFolderWithConfirmation(folderRelPath);
                return;
            }
            GUI.backgroundColor = Color.white;
        }
        else
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("※ 基本カテゴリは移動・削除不可", EditorStyles.miniLabel);
        }

        EditorGUILayout.EndVertical();
    }
}

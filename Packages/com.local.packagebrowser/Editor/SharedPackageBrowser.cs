using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

public class SharedPackageBrowser : EditorWindow
{
    private const string PrefKeyRootPath = "SharedPackageBrowser_RootPath";
    private const string PrefKeyCardWidth = "SharedPackageBrowser_CardWidth";
    private const string PrefKeySidebarWidth = "SharedPackageBrowser_SidebarWidth";
    private const string CatalogFileName = "_catalog.json";
    private const string ImportDestRoot = "Assets/_SharedImported";

    private static readonly string[] DefaultCategoryFolders =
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

    private string rootPath = "";
    private string searchQuery = "";
    private string selectedFolderFilter = "";
    private string newSubFolderName = "";
    private int selectedCategoryTab = 0;
    private float cardWidth = 175f;
    private float sidebarWidth = 240f;
    private bool isResizingSidebar = false;

    private Vector2 leftScrollPos;
    private Vector2 rightScrollPos;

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
        win.minSize = new Vector2(820, 500);
    }

    private void OnEnable()
    {
        rootPath = EditorPrefs.GetString(PrefKeyRootPath, rootPath);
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

    private void BuildAndSaveCatalog()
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
                    });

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
        RebuildFolderTreeFromDiskAndCatalog(resetExpanded: true);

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

        // 空のカテゴリフォルダも含めてツリーに表示するため実ディレクトリも取得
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

        // 6大カテゴリを優先順で先頭に並べ、それ以外は名前順でソート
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
            EditorGUILayout.HelpBox("共通フォルダが存在しません。「参照...」からフォルダを指定してください。", MessageType.Warning);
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

        // 1段目: パス設定 & カタログ更新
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
        if (GUILayout.Button("カタログ更新", GUILayout.Width(86)))
        {
            LoadOrBuildCatalog(forceRebuild: true);
        }
        EditorGUILayout.EndHorizontal();

        // 2段目: カテゴリタブ & 検索 & カードサイズ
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

        // 3段目: 一括アクションバー
        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = selectedPaths.Count > 0 ? new Color(0.35f, 0.75f, 0.45f) : Color.white;
        GUI.enabled = selectedPaths.Count > 0;
        if (GUILayout.Button($"選択した {selectedPaths.Count} 件をプロジェクトへコピー導入", GUILayout.Height(26)))
        {
            var targets = catalog.entries.Where(e => selectedPaths.Contains(e.relativePath)).ToList();
            selectedPaths.Clear();
            ImportEntries(targets);
        }
        GUI.enabled = true;
        GUI.backgroundColor = Color.white;

        if (GUILayout.Button("選択解除", GUILayout.Width(72), GUILayout.Height(26)))
        {
            selectedPaths.Clear();
        }

        GUILayout.FlexibleSpace();
        EditorGUILayout.LabelField($"カタログ: {catalog.entries.Count} 件 (更新: {catalog.updatedAt})", EditorStyles.miniLabel, GUILayout.Width(250));
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.EndVertical();
    }

    private void DrawLeftSidebar()
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Width(sidebarWidth), GUILayout.ExpandHeight(true));

        // サイドバーヘッダー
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

        // ルート「すべて表示」
        bool isAllActive = string.IsNullOrEmpty(selectedFolderFilter);
        GUI.backgroundColor = isAllActive ? new Color(0.35f, 0.6f, 0.95f) : Color.white;
        if (GUILayout.Button("📁 すべて表示", leftBtnStyle))
        {
            selectedFolderFilter = "";
        }
        GUI.backgroundColor = Color.white;

        // 階層ツリー描画
        foreach (string folder in allFolders)
        {
            if (!IsFolderVisibleInTree(folder)) continue;

            int depth = folder.Count(c => c == '/');
            string label = folder.Split('/').Last();
            bool hasChildren = foldersWithChildren.Contains(folder);
            bool isExpanded = expandedFolders.Contains(folder);
            bool isActive = string.Equals(selectedFolderFilter, folder, StringComparison.OrdinalIgnoreCase);

            EditorGUILayout.BeginHorizontal();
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

            GUI.backgroundColor = isActive ? new Color(0.35f, 0.6f, 0.95f) : Color.white;
            if (GUILayout.Button(new GUIContent(label, folder), leftBtnStyle, GUILayout.ExpandWidth(true)))
            {
                selectedFolderFilter = folder;
            }
            GUI.backgroundColor = Color.white;

            EditorGUILayout.EndHorizontal();
        }

        EditorGUILayout.EndScrollView();

        // サイドバー下部: サブフォルダ作成 & エクスプローラーで開く（共有・整理用）
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        string targetDisplay = string.IsNullOrEmpty(selectedFolderFilter) ? "ルート (Assets)" : selectedFolderFilter;
        EditorGUILayout.LabelField($"選択中: {targetDisplay}", EditorStyles.miniLabel);

        EditorGUILayout.BeginHorizontal();
        newSubFolderName = EditorGUILayout.TextField(newSubFolderName);
        if (GUILayout.Button("フォルダ追加", GUILayout.Width(74)))
        {
            CreateSubFolderInSelected();
        }
        EditorGUILayout.EndHorizontal();

        if (GUILayout.Button("エクスプローラーで開く（共有・整理）", GUILayout.Height(22)))
        {
            OpenSelectedFolderInExplorer();
        }
        EditorGUILayout.EndVertical();

        EditorGUILayout.EndVertical();
    }

    private void CreateSubFolderInSelected()
    {
        string trimmed = (newSubFolderName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(rootPath)) return;

        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            trimmed = trimmed.Replace(invalid.ToString(), "");
        }
        if (string.IsNullOrEmpty(trimmed)) return;

        string baseDir = string.IsNullOrEmpty(selectedFolderFilter)
            ? rootPath
            : Path.Combine(rootPath, selectedFolderFilter);

        string newDir = Path.Combine(baseDir, trimmed);
        if (!Directory.Exists(newDir))
        {
            Directory.CreateDirectory(newDir);
        }

        if (!string.IsNullOrEmpty(selectedFolderFilter))
        {
            expandedFolders.Add(selectedFolderFilter);
        }

        newSubFolderName = "";
        GUI.FocusControl(null);
        RebuildFolderTreeFromDiskAndCatalog(resetExpanded: false);
    }

    private void OpenSelectedFolderInExplorer()
    {
        if (!Directory.Exists(rootPath)) return;

        string targetDir = string.IsNullOrEmpty(selectedFolderFilter)
            ? rootPath
            : Path.Combine(rootPath, selectedFolderFilter);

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
            EditorGUILayout.HelpBox("このフォルダにはまだアセットがありません。エクスプローラーで配置後に「カタログ更新」を押してください。", MessageType.Info);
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
        EditorGUILayout.BeginVertical("box", GUILayout.Width(width), GUILayout.Height(height));
        GUI.backgroundColor = Color.white;

        // 上段: 選択チェック & 拡張子バッジ & 導入済み表示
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

        // 中段: サムネイルエリア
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

        if (Event.current.type == EventType.MouseDown && thumbRect.Contains(Event.current.mousePosition))
        {
            if (isSelected) selectedPaths.Remove(entry.relativePath);
            else selectedPaths.Add(entry.relativePath);
            Event.current.Use();
            Repaint();
        }

        var nameStyle = new GUIStyle(EditorStyles.label) { clipping = TextClipping.Clip };
        EditorGUILayout.LabelField(new GUIContent(entry.fileName, entry.relativePath), nameStyle);
        EditorGUILayout.LabelField($"{entry.folderPath} ({FormatSize(entry.fileSize)})", EditorStyles.miniLabel);

        if (GUILayout.Button("コピー導入", GUILayout.Height(20)))
        {
            ImportEntries(new List<AssetEntry> { entry });
        }

        EditorGUILayout.EndVertical();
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

    private void ImportEntries(List<AssetEntry> targets)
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

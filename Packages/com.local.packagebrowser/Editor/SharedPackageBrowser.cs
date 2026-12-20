using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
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
    private const string ThumbCacheFolderName = "_thumbcache";
    private const string TempExtractPrefix = "_temp_extract_";
    private const string ImportDestRoot = "Assets/_SharedImported";
    private const int ThumbMaxResolution = 256;
    private const int MaxThumbLoadsPerFrame = 3;
    private const double MaxThumbLoadMsPerFrame = 6.0;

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
        public List<string> folders = new List<string>();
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
        public int targetMode; // 0: 個別フォルダ(ZIP名), 1: 親フォルダ直下, 2: 他ZIPと同じフォルダ
        public string sameAsZipFullPath = "";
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
    private string inlineEditMode = ""; // "rename_asset", "rename_folder", "create_subfolder", "create_root_folder"
    private string inlineEditTarget = "";
    private string inlineEditText = "";
    private bool inlineEditNeedsFocus = false;

    // ドラッグ＆ドロップおよび複数選択用ステート
    private Vector2 mouseDownPos;
    private bool isPotentialDrag = false;
    private string dragSourceType = ""; // "Assets" or "Folder"
    private List<AssetEntry> dragAssetPayload = new List<AssetEntry>();
    private string dragFolderPayload = "";
    private string lastClickedAssetPath = "";

    private CatalogData catalog = new CatalogData();
    private List<string> allFolders = new List<string>();
    private HashSet<string> foldersWithChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> expandedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> selectedPaths = new HashSet<string>();
    [SerializeField] private List<string> serializedSelectedPaths = new List<string>();
    private HashSet<string> importedHistory = new HashSet<string>();
    private HashSet<string> importedRelPathCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Texture2D> thumbnailCache = new Dictionary<string, Texture2D>();

    // 高速化用キャッシュ・仮想化ステート
    private int catalogRevision = 0;
    private int cachedFilterRevision = -1;
    private string cachedFilterFolder = null;
    private string cachedFilterQuery = null;
    private int cachedFilterCategory = -1;
    private List<AssetEntry> cachedFilteredEntries = new List<AssetEntry>();

    private string hoveredTreeFolder = null;
    private string nextHoveredTreeFolder = null;
    private float rightScrollViewHeight = 420f;
    private int cachedFirstVisibleRow = 0;
    private int cachedLastVisibleRow = -1;
    private int thumbLoadsThisFrame = 0;
    private double thumbLoadMsThisFrame = 0;
    private bool hasPendingThumbnails = false;
    private bool repaintScheduledForThumbs = false;

    [MenuItem("Tools/Shared Package Browser")]
    public static void ShowWindow()
    {
        var win = GetWindow<SharedPackageBrowser>("Shared Asset Browser");
        win.minSize = new Vector2(460, 360);
        win.wantsMouseMove = true;
    }

    private void OnEnable()
    {
        wantsMouseMove = true;
        rootPath = EditorPrefs.GetString(PrefKeyRootPath, rootPath);
        string defaultDl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        downloadsPath = EditorPrefs.GetString(PrefKeyDownloadsPath, defaultDl);
        cardWidth = EditorPrefs.GetFloat(PrefKeyCardWidth, 175f);
        sidebarWidth = EditorPrefs.GetFloat(PrefKeySidebarWidth, 240f);

        selectedPaths = new HashSet<string>(serializedSelectedPaths ?? new List<string>());
        EnsureDefaultCategoryFolders();
        RefreshImportedCache();
        LoadOrBuildCatalog(forceRebuild: false, preserveValidSelection: true);
    }

    private void OnDisable()
    {
        serializedSelectedPaths = selectedPaths.ToList();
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

    private bool IsIgnoredInternalPath(string relPath)
    {
        if (string.IsNullOrEmpty(relPath)) return false;
        string normalized = relPath.Replace('\\', '/').TrimStart('/');
        return normalized.Equals(ThumbCacheFolderName, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(ThumbCacheFolderName + "/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(TempExtractPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private void PruneMissingSelections()
    {
        if (selectedPaths.Count == 0) return;
        var validPaths = new HashSet<string>(catalog.entries.Select(e => e.relativePath));
        selectedPaths.RemoveWhere(p => !validPaths.Contains(p));
    }

    private void LoadOrBuildCatalog(bool forceRebuild, bool preserveValidSelection = false)
    {
        if (!preserveValidSelection)
        {
            selectedPaths.Clear();
        }
        CancelInlineEdit();
        ClearThumbnailCache();

        if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath))
        {
            catalog = new CatalogData();
            catalogRevision++;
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
                catalogRevision++;
                if (preserveValidSelection) PruneMissingSelections();
                bool hasSavedFolders = catalog.folders != null && catalog.folders.Count > 0;
                RebuildFolderTreeFromDiskAndCatalog(resetExpanded: true, scanDisk: !hasSavedFolders);
                if (!hasSavedFolders)
                {
                    SaveCatalogJson();
                }
                return;
            }
            catch
            {
                // 破損時は再構築
            }
        }

        BuildAndSaveCatalog(preserveExpandedState: preserveValidSelection);
    }

    public void BuildAndSaveCatalog(bool preserveExpandedState = false)
    {
        EnsureDefaultCategoryFolders();
        RefreshImportedCache();

        var newCatalog = new CatalogData
        {
            updatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        var files = Directory.GetFiles(rootPath, "*.*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Equals(CatalogFileName, StringComparison.OrdinalIgnoreCase))
            .Where(f => !IsIgnoredInternalPath(f.Substring(rootPath.Length).TrimStart('\\', '/')))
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
        catalogRevision++;
        PruneMissingSelections();
        RebuildFolderTreeFromDiskAndCatalog(resetExpanded: !preserveExpandedState, scanDisk: true);
        SaveCatalogJson();
    }

    private void SaveCatalogJson()
    {
        catalogRevision++;
        if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath)) return;
        try
        {
            catalog.folders = allFolders.ToList();
            File.WriteAllText(GetCatalogPath(), JsonUtility.ToJson(catalog, true));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SharedPackageBrowser] カタログ保存に失敗: {ex.Message}");
        }
    }

    private void RebuildFolderTreeFromDiskAndCatalog(bool resetExpanded, bool scanDisk = true)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foldersWithChildren.Clear();

        if (scanDisk && Directory.Exists(rootPath))
        {
            foreach (string fullDir in Directory.GetDirectories(rootPath, "*", SearchOption.AllDirectories))
            {
                string relDir = fullDir.Substring(rootPath.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (!string.IsNullOrEmpty(relDir) && !IsIgnoredInternalPath(relDir))
                {
                    AddFolderPathToTreeSet(relDir, set);
                }
            }
        }
        else if (catalog.folders != null)
        {
            foreach (string folder in catalog.folders)
            {
                if (!string.IsNullOrEmpty(folder) && !IsIgnoredInternalPath(folder))
                {
                    AddFolderPathToTreeSet(folder, set);
                }
            }
        }

        foreach (var e in catalog.entries)
        {
            if (!string.IsNullOrEmpty(e.folderPath) && !IsIgnoredInternalPath(e.folderPath))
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

        catalog.folders = allFolders.ToList();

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

    public void ClearThumbnailCache()
    {
        foreach (var tex in thumbnailCache.Values)
        {
            if (tex != null) DestroyImmediate(tex);
        }
        thumbnailCache.Clear();
    }

    private string GetThumbCacheFilePath(string thumbRelPath)
    {
        string cacheDir = Path.Combine(rootPath, ThumbCacheFolderName);
        using (var sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(thumbRelPath.ToLowerInvariant()));
            var sb = new StringBuilder(32);
            for (int i = 0; i < 16; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return Path.Combine(cacheDir, sb.ToString() + ".png");
        }
    }

    private Texture2D ResizeTextureToMax(Texture2D source, int maxSize)
    {
        int w = source.width;
        int h = source.height;
        if (w <= maxSize && h <= maxSize) return source;

        float scale = Mathf.Min((float)maxSize / w, (float)maxSize / h);
        int newW = Mathf.Max(2, Mathf.RoundToInt(w * scale));
        int newH = Mathf.Max(2, Mathf.RoundToInt(h * scale));

        source.filterMode = FilterMode.Bilinear;
        RenderTexture rt = RenderTexture.GetTemporary(newW, newH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        RenderTexture prev = RenderTexture.active;
        try
        {
            RenderTexture.active = rt;
            GL.Clear(true, true, Color.clear);
            Graphics.Blit(source, rt);
            var resized = new Texture2D(newW, newH, TextureFormat.RGBA32, false);
            resized.ReadPixels(new Rect(0, 0, newW, newH), 0, 0);
            resized.Apply(false, false);
            return resized;
        }
        finally
        {
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    private Texture2D GetThumbnail(AssetEntry entry)
    {
        if (string.IsNullOrEmpty(entry.thumbnailRelativePath)) return null;
        if (thumbnailCache.TryGetValue(entry.thumbnailRelativePath, out var cached)) return cached;

        // 1フレームあたりのサムネ読み込み上限（起動直後のフリーズを防止）
        if (thumbLoadsThisFrame >= MaxThumbLoadsPerFrame || thumbLoadMsThisFrame >= MaxThumbLoadMsPerFrame)
        {
            hasPendingThumbnails = true;
            return null;
        }

        string fullThumbPath = Path.Combine(rootPath, entry.thumbnailRelativePath);
        if (!File.Exists(fullThumbPath))
        {
            thumbnailCache[entry.thumbnailRelativePath] = null;
            return null;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            string cacheFile = GetThumbCacheFilePath(entry.thumbnailRelativePath);
            if (File.Exists(cacheFile) && File.GetLastWriteTimeUtc(cacheFile) >= File.GetLastWriteTimeUtc(fullThumbPath))
            {
                byte[] cachedBytes = File.ReadAllBytes(cacheFile);
                var cachedTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (cachedTex.LoadImage(cachedBytes))
                {
                    thumbnailCache[entry.thumbnailRelativePath] = cachedTex;
                    return cachedTex;
                }
                DestroyImmediate(cachedTex);
            }

            byte[] bytes = File.ReadAllBytes(fullThumbPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (tex.LoadImage(bytes))
            {
                Texture2D finalTex = ResizeTextureToMax(tex, ThumbMaxResolution);
                if (finalTex != tex)
                {
                    DestroyImmediate(tex);
                }

                // 縮小サムネイルを _thumbcache に保存して次回以降の起動を高速化
                try
                {
                    string cacheDir = Path.GetDirectoryName(cacheFile);
                    if (!string.IsNullOrEmpty(cacheDir) && !Directory.Exists(cacheDir))
                    {
                        var dirInfo = Directory.CreateDirectory(cacheDir);
                        dirInfo.Attributes |= FileAttributes.Hidden;
                    }
                    File.WriteAllBytes(cacheFile, finalTex.EncodeToPNG());
                }
                catch { }

                thumbnailCache[entry.thumbnailRelativePath] = finalTex;
                return finalTex;
            }
            DestroyImmediate(tex);
        }
        catch { }
        finally
        {
            sw.Stop();
            thumbLoadsThisFrame++;
            thumbLoadMsThisFrame += sw.Elapsed.TotalMilliseconds;
        }

        thumbnailCache[entry.thumbnailRelativePath] = null;
        return null;
    }

    private void OnGUI()
    {
        if (Event.current.type == EventType.Layout)
        {
            thumbLoadsThisFrame = 0;
            thumbLoadMsThisFrame = 0;
            hasPendingThumbnails = false;
        }
        if (Event.current.type == EventType.MouseMove)
        {
            nextHoveredTreeFolder = null;
        }

        HandleGlobalDragAndShortcuts();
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

        float maxSidebar = Mathf.Max(130f, Mathf.Min(position.width * 0.45f, position.width - 230f));
        sidebarWidth = Mathf.Clamp(sidebarWidth, 130f, maxSidebar);

        EditorGUILayout.BeginHorizontal();
        DrawLeftSidebar();
        DrawVerticalSplitter(maxSidebar);
        DrawRightGridArea();
        EditorGUILayout.EndHorizontal();

        // ツリーのホバー変化時のみ再描画（グリッド上のマウス移動での過剰再描画を防止）
        if (Event.current.type == EventType.MouseMove && nextHoveredTreeFolder != hoveredTreeFolder)
        {
            hoveredTreeFolder = nextHoveredTreeFolder;
            Repaint();
        }

        // 未読み込みのサムネイルがある場合は次フレームで段階ロードを継続
        if (Event.current.type == EventType.Repaint && hasPendingThumbnails && !repaintScheduledForThumbs)
        {
            repaintScheduledForThumbs = true;
            EditorApplication.delayCall += () =>
            {
                repaintScheduledForThumbs = false;
                if (this != null) Repaint();
            };
        }
    }

    private void HandleGlobalDragAndShortcuts()
    {
        Event e = Event.current;

        // ドラッグ開始判定（マウスを一定距離動かしたらドラッグ開始）
        if (isPotentialDrag && e.type == EventType.MouseDrag && Vector2.Distance(mouseDownPos, e.mousePosition) > 6f)
        {
            isPotentialDrag = false;
            DragAndDrop.PrepareStartDrag();
            DragAndDrop.SetGenericData("SPB_DragType", dragSourceType);
            if (dragSourceType == "Assets")
            {
                DragAndDrop.SetGenericData("SPB_Assets", dragAssetPayload);
                string title = dragAssetPayload.Count > 1
                    ? $"{dragAssetPayload.Count} 件のアセット"
                    : dragAssetPayload[0].fileName;
                DragAndDrop.StartDrag(title);
            }
            else if (dragSourceType == "Folder")
            {
                DragAndDrop.SetGenericData("SPB_Folder", dragFolderPayload);
                DragAndDrop.StartDrag(dragFolderPayload.Split('/').Last());
            }
            e.Use();
        }
        else if (e.type == EventType.MouseUp || e.type == EventType.DragExited)
        {
            isPotentialDrag = false;
        }

        // キーボードショートカット（テキスト入力中でない場合のみ）
        if (!isZipOrganizerMode && string.IsNullOrEmpty(inlineEditMode) && string.IsNullOrEmpty(GUI.GetNameOfFocusedControl()) && e.type == EventType.KeyDown)
        {
            if (e.keyCode == KeyCode.F2)
            {
                if (selectedPaths.Count == 1)
                {
                    var entry = catalog.entries.FirstOrDefault(x => selectedPaths.Contains(x.relativePath));
                    if (entry != null)
                    {
                        StartInlineEdit("rename_asset", entry.relativePath, Path.GetFileNameWithoutExtension(entry.fileName));
                        e.Use();
                    }
                }
                else if (selectedPaths.Count == 0 && !string.IsNullOrEmpty(selectedFolderFilter))
                {
                    bool isRootCat = DefaultCategoryFolders.Any(c => c.Equals(selectedFolderFilter, StringComparison.OrdinalIgnoreCase));
                    if (!isRootCat)
                    {
                        StartInlineEdit("rename_folder", selectedFolderFilter, selectedFolderFilter.Split('/').Last());
                        e.Use();
                    }
                }
            }
            else if (e.keyCode == KeyCode.Delete)
            {
                if (selectedPaths.Count > 0)
                {
                    var targets = catalog.entries.Where(x => selectedPaths.Contains(x.relativePath)).ToList();
                    e.Use();
                    EditorApplication.delayCall += () => DeleteEntriesWithConfirmation(targets);
                }
                else if (!string.IsNullOrEmpty(selectedFolderFilter))
                {
                    string targetFolder = selectedFolderFilter;
                    e.Use();
                    EditorApplication.delayCall += () => DeleteFolderWithConfirmation(targetFolder);
                }
            }
            else if (e.keyCode == KeyCode.A && (e.control || e.command))
            {
                var visible = FilterEntries();
                foreach (var item in visible) selectedPaths.Add(item.relativePath);
                e.Use();
                Repaint();
            }
            else if (e.keyCode == KeyCode.Escape && selectedPaths.Count > 0)
            {
                selectedPaths.Clear();
                e.Use();
                Repaint();
            }
        }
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
            sidebarWidth = Mathf.Clamp(e.mousePosition.x - 4f, 130f, maxSidebar);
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
            SwitchToZipOrganizerMode(!isZipOrganizerMode);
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
        selectedCategoryTab = GUILayout.Toolbar(selectedCategoryTab, CategoryTabs, GUILayout.MinWidth(240f), GUILayout.MaxWidth(450f), GUILayout.ExpandWidth(true));

        GUILayout.Space(8);
        EditorGUILayout.LabelField("検索:", GUILayout.Width(34));
        searchQuery = EditorGUILayout.TextField(searchQuery, GUILayout.MinWidth(50f));
        if (GUILayout.Button("×", GUILayout.Width(24)))
        {
            searchQuery = "";
            GUI.FocusControl(null);
        }

        GUILayout.Space(8);
        EditorGUILayout.LabelField("サイズ:", GUILayout.Width(42));
        float newWidth = GUILayout.HorizontalSlider(cardWidth, 110f, 280f, GUILayout.Width(80));
        if (!Mathf.Approximately(newWidth, cardWidth))
        {
            cardWidth = newWidth;
            EditorPrefs.SetFloat(PrefKeyCardWidth, cardWidth);
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = selectedPaths.Count > 0 ? new Color(0.35f, 0.75f, 0.45f) : Color.white;
        GUI.enabled = selectedPaths.Count > 0;
        if (GUILayout.Button($"選択した {selectedPaths.Count} 件をプロジェクトへ導入", GUILayout.Height(26)))
        {
            var targets = catalog.entries.Where(e => selectedPaths.Contains(e.relativePath)).ToList();
            selectedPaths.Clear();
            ImportEntries(targets);
        }

        GUI.backgroundColor = selectedPaths.Count > 0 ? new Color(0.45f, 0.7f, 1f) : Color.white;
        Rect moveBtnRect = GUILayoutUtility.GetRect(new GUIContent("移動先を選択 ▾"), GUI.skin.button, GUILayout.Width(104), GUILayout.Height(26));
        if (GUI.Button(moveBtnRect, "移動先を選択 ▾"))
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

        if (selectedPaths.Count > 0)
        {
            var visible = FilterEntries();
            int visibleSelCount = visible.Count(e => selectedPaths.Contains(e.relativePath));
            int hiddenSelCount = selectedPaths.Count - visibleSelCount;
            if (hiddenSelCount > 0)
            {
                GUI.contentColor = new Color(1f, 0.85f, 0.45f);
                EditorGUILayout.LabelField($"※別フォルダ等にも {hiddenSelCount} 件選択中", EditorStyles.miniLabel, GUILayout.Width(175));
                GUI.contentColor = Color.white;
            }
        }

        GUILayout.FlexibleSpace();
        EditorGUILayout.LabelField("ヒント: D&D移動 / 右クリックメニュー / Escで選択解除", EditorStyles.miniLabel);
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.EndVertical();
    }

    public void SwitchToZipOrganizerMode(bool enable)
    {
        isZipOrganizerMode = enable;
        CancelInlineEdit();
        if (isZipOrganizerMode)
        {
            ScanDownloadsFolder();
        }
        Repaint();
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

    private void DrawInlineEditBox(Action<string> onCommit)
    {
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
                EditorApplication.delayCall += () => onCommit?.Invoke(val);
            }
            else if (e.keyCode == KeyCode.Escape)
            {
                CancelInlineEdit();
                e.Use();
                Repaint();
            }
        }

        GUI.backgroundColor = new Color(0.35f, 0.8f, 0.5f);
        if (GUILayout.Button("✓", GUILayout.Width(22), GUILayout.Height(18)))
        {
            string val = inlineEditText;
            CancelInlineEdit();
            EditorApplication.delayCall += () => onCommit?.Invoke(val);
        }
        GUI.backgroundColor = new Color(0.9f, 0.45f, 0.45f);
        if (GUILayout.Button("×", GUILayout.Width(22), GUILayout.Height(18)))
        {
            CancelInlineEdit();
            Repaint();
        }
        GUI.backgroundColor = Color.white;
        EditorGUILayout.EndHorizontal();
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
        zipSearchQuery = EditorGUILayout.TextField(zipSearchQuery, GUILayout.Width(200));
        if (GUILayout.Button("×", GUILayout.Width(24)))
        {
            zipSearchQuery = "";
            GUI.FocusControl(null);
        }

        GUILayout.Space(10);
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
        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = selectedCount > 0 ? new Color(0.35f, 0.8f, 0.5f) : Color.white;
        GUI.enabled = selectedCount > 0;
        if (GUILayout.Button($"選択した {selectedCount} 個のZIPを指定先へ展開 ＆ カタログ更新", GUILayout.Height(30), GUILayout.ExpandWidth(true)))
        {
            ExecuteBatchZipExtract();
        }
        GUI.backgroundColor = Color.white;

        GUI.enabled = selectedCount >= 2;
        if (GUILayout.Button(new GUIContent("選択ZIPを先頭と同じフォルダにまとめる", "チェックを入れた複数のZIPの展開先を、チェック済み先頭ZIPと同じフォルダに統一します"), GUILayout.Height(30), GUILayout.Width(245)))
        {
            var checkedItems = zipQueue.Where(z => z.selected).ToList();
            if (checkedItems.Count >= 2)
            {
                var anchor = checkedItems[0];
                if (anchor.targetMode == 2)
                {
                    anchor.targetMode = 0;
                    anchor.sameAsZipFullPath = "";
                }
                for (int i = 1; i < checkedItems.Count; i++)
                {
                    checkedItems[i].targetMode = 2;
                    checkedItems[i].sameAsZipFullPath = anchor.zipFullPath;
                }
            }
        }

        GUI.enabled = zipQueue.Count > 0;
        if (GUILayout.Button("展開先リセット", GUILayout.Height(30), GUILayout.Width(105)))
        {
            var resetTargets = selectedCount > 0 ? zipQueue.Where(z => z.selected) : zipQueue;
            foreach (var z in resetTargets)
            {
                z.targetMode = 0;
                z.sameAsZipFullPath = "";
            }
        }

        if (!string.IsNullOrEmpty(selectedFolderFilter))
        {
            GUI.enabled = selectedCount > 0;
            if (GUILayout.Button(new GUIContent($"選択中フォルダを反映", $"選択中のZIPの展開先を「{selectedFolderFilter}」に設定します"), GUILayout.Height(30), GUILayout.Width(135)))
            {
                string[] parts = selectedFolderFilter.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                int catIdx = 0;
                string sub = "";
                if (parts.Length > 0)
                {
                    int foundCat = Array.FindIndex(DefaultCategoryFolders, c => c.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
                    if (foundCat >= 0)
                    {
                        catIdx = foundCat;
                        sub = parts.Length > 1 ? string.Join("/", parts.Skip(1)) : "";
                    }
                    else
                    {
                        sub = selectedFolderFilter;
                    }
                }
                foreach (var z in zipQueue.Where(item => item.selected))
                {
                    z.categoryIndex = catIdx;
                    z.subFolder = sub;
                    if (z.targetMode == 2)
                    {
                        z.targetMode = 0;
                        z.sameAsZipFullPath = "";
                    }
                }
            }
        }
        GUI.enabled = true;
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField("展開先ルール: 通常は <カテゴリ>\\(任意サブフォルダ)\\<ZIP名> に展開（二重フォルダは自動解消）。「展開先モード」で親フォルダ直下や他ZIPと同じフォルダを指定できます。", EditorStyles.miniLabel);

        if (!Directory.Exists(downloadsPath))
        {
            EditorGUILayout.HelpBox("ダウンロードフォルダが見つかりません。「参照...」から指定してください。", MessageType.Warning);
            EditorGUILayout.EndVertical();
            return;
        }

        EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
        GUILayout.Label("選択", GUILayout.Width(36));
        GUILayout.Label("ZIPファイル名", GUILayout.ExpandWidth(true));
        GUILayout.Label("サイズ", GUILayout.Width(62));
        GUILayout.Label("展開先モード (他ZIPと同梱)", GUILayout.Width(175));
        GUILayout.Label("展開先カテゴリ", GUILayout.Width(105));
        GUILayout.Label("サブフォルダ(任意: Sio等)", GUILayout.Width(145));
        GUILayout.Label("単体実行", GUILayout.Width(76));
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
            EditorGUILayout.LabelField(FormatSize(item.fileSize), EditorStyles.miniLabel, GUILayout.Width(62));

            // 展開先モード（個別フォルダ / 親フォルダ直下 / 他ZIPと同じフォルダ）
            var otherCandidates = zipQueue
                .Where(other => !string.Equals(other.zipFullPath, item.zipFullPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(other => other.selected)
                .ThenBy(other => other.zipFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var modeLabels = new List<string> { "個別フォルダ (ZIP名)", "親フォルダ直下" };
            var candidatePaths = new List<string>();
            foreach (var cand in otherCandidates)
            {
                string candName = Path.GetFileNameWithoutExtension(cand.zipFileName);
                modeLabels.Add("↳ " + candName);
                candidatePaths.Add(cand.zipFullPath);
            }

            int currentPopupIndex = 0;
            if (item.targetMode == 1)
            {
                currentPopupIndex = 1;
            }
            else if (item.targetMode == 2 && !string.IsNullOrEmpty(item.sameAsZipFullPath))
            {
                int foundCand = candidatePaths.FindIndex(p => string.Equals(p, item.sameAsZipFullPath, StringComparison.OrdinalIgnoreCase));
                if (foundCand >= 0)
                {
                    currentPopupIndex = 2 + foundCand;
                }
                else
                {
                    item.targetMode = 0;
                    item.sameAsZipFullPath = "";
                }
            }

            int newPopupIndex = EditorGUILayout.Popup(currentPopupIndex, modeLabels.ToArray(), GUILayout.Width(170));
            if (newPopupIndex != currentPopupIndex)
            {
                if (newPopupIndex == 0)
                {
                    item.targetMode = 0;
                    item.sameAsZipFullPath = "";
                }
                else if (newPopupIndex == 1)
                {
                    item.targetMode = 1;
                    item.sameAsZipFullPath = "";
                }
                else
                {
                    item.targetMode = 2;
                    item.sameAsZipFullPath = candidatePaths[newPopupIndex - 2];
                }
            }

            if (item.targetMode == 2)
            {
                var targetItem = ResolveZipTargetItem(item);
                string resolvedCat = DefaultCategoryFolders[Mathf.Clamp(targetItem.categoryIndex, 0, DefaultCategoryFolders.Length - 1)];
                string resolvedFolderLabel = targetItem.targetMode == 1
                    ? "(親直下)"
                    : Path.GetFileNameWithoutExtension(targetItem.zipFileName);
                string previewSub = string.IsNullOrEmpty(targetItem.subFolder)
                    ? resolvedFolderLabel
                    : targetItem.subFolder + "/" + resolvedFolderLabel;

                EditorGUI.BeginDisabledGroup(true);
                EditorGUILayout.Popup(targetItem.categoryIndex, DefaultCategoryFolders, GUILayout.Width(100));
                EditorGUILayout.TextField("→ " + previewSub, GUILayout.Width(140));
                EditorGUI.EndDisabledGroup();
            }
            else
            {
                item.categoryIndex = EditorGUILayout.Popup(item.categoryIndex, DefaultCategoryFolders, GUILayout.Width(100));
                item.subFolder = EditorGUILayout.TextField(item.subFolder, GUILayout.Width(140));
            }

            if (GUILayout.Button("これだけ展開", GUILayout.Width(76)))
            {
                var targetItem = item;
                EditorApplication.delayCall += () =>
                {
                    ExtractSingleZipItem(targetItem);
                    ScanDownloadsFolder();
                    ClearThumbnailCache();
                    BuildAndSaveCatalog(preserveExpandedState: true);
                    Repaint();
                };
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

    private ZipQueueItem ResolveZipTargetItem(ZipQueueItem item)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ZipQueueItem current = item;

        while (current != null && current.targetMode == 2 && !string.IsNullOrEmpty(current.sameAsZipFullPath))
        {
            if (!visited.Add(current.zipFullPath ?? ""))
                break;

            var next = zipQueue.FirstOrDefault(z => string.Equals(z.zipFullPath, current.sameAsZipFullPath, StringComparison.OrdinalIgnoreCase));
            if (next == null)
                break;

            current = next;
        }

        return current ?? item;
    }

    private string ResolveZipDestination(ZipQueueItem item)
    {
        ZipQueueItem target = ResolveZipTargetItem(item);
        string categoryName = DefaultCategoryFolders[Mathf.Clamp(target.categoryIndex, 0, DefaultCategoryFolders.Length - 1)];
        string destBase = Path.Combine(rootPath, categoryName);

        string cleanSub = SanitizeRelativeSubPath(target.subFolder);
        if (!string.IsNullOrEmpty(cleanSub))
        {
            destBase = Path.Combine(destBase, cleanSub);
        }

        if (target.targetMode == 1)
        {
            return destBase;
        }

        string zipFolderName = SanitizeFileName(Path.GetFileNameWithoutExtension(target.zipFileName));
        return Path.Combine(destBase, zipFolderName);
    }

    private void FlattenSingleMatchingSubFolder(string targetDir, string expectedFolderName)
    {
        if (!Directory.Exists(targetDir) || string.IsNullOrEmpty(expectedFolderName)) return;

        string[] files = Directory.GetFiles(targetDir);
        string[] subDirs = Directory.GetDirectories(targetDir);
        if (files.Length != 0 || subDirs.Length != 1) return;

        string onlySubDir = subDirs[0];
        string childName = Path.GetFileName(onlySubDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.Equals(expectedFolderName, childName, StringComparison.OrdinalIgnoreCase))
            return;

        string tempDir = Path.Combine(targetDir, "__temp_flatten_" + Guid.NewGuid().ToString("N"));
        Directory.Move(onlySubDir, tempDir);
        MergeDirectoryContents(tempDir, targetDir);
        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private void MergeDirectoryContents(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir)) return;
        Directory.CreateDirectory(destDir);

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            string name = Path.GetFileName(subDir);
            string destSub = Path.Combine(destDir, name);
            if (!Directory.Exists(destSub))
            {
                Directory.Move(subDir, destSub);
            }
            else
            {
                MergeDirectoryContents(subDir, destSub);
                if (Directory.Exists(subDir))
                {
                    Directory.Delete(subDir, recursive: true);
                }
            }
        }

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            string destFile = Path.Combine(destDir, name);
            if (File.Exists(destFile))
            {
                File.Delete(destFile);
            }
            File.Move(file, destFile);
        }
    }

    private bool ExtractSingleZipItem(ZipQueueItem item)
    {
        if (!File.Exists(item.zipFullPath)) return false;

        string finalDestDir = ResolveZipDestination(item);
        string ownZipFolderName = SanitizeFileName(Path.GetFileNameWithoutExtension(item.zipFileName));
        string tempRoot = Path.Combine(rootPath, TempExtractPrefix + Guid.NewGuid().ToString("N"));
        string tempZipDir = Path.Combine(tempRoot, ownZipFolderName);

        try
        {
            Directory.CreateDirectory(tempZipDir);
            ExtractZipWithJapaneseEncoding(item.zipFullPath, tempZipDir);
            FlattenDuplicateSubFolder(tempZipDir);

            if (item.targetMode == 2)
            {
                string destFolderName = Path.GetFileName(finalDestDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                FlattenSingleMatchingSubFolder(tempZipDir, destFolderName);
            }

            Directory.CreateDirectory(finalDestDir);
            MergeDirectoryContents(tempZipDir, finalDestDir);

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
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch { }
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
    // メインのアセットブラウザビュー（エクスプローラー準拠の直感操作）
    // =========================================================================
    public List<string> GetAllFolders() => allFolders;

    public void ExpandAllFolders()
    {
        expandedFolders = new HashSet<string>(allFolders, StringComparer.OrdinalIgnoreCase);
        Repaint();
    }

    public void CollapseAllFolders()
    {
        expandedFolders.Clear();
        Repaint();
    }

    public void SelectAllVisibleEntries()
    {
        foreach (var e in FilterEntries())
        {
            selectedPaths.Add(e.relativePath);
        }
        Repaint();
    }

    public void ClearSelection()
    {
        selectedPaths.Clear();
        Repaint();
    }

    private void DrawLeftSidebar()
    {
        Rect sidebarRect = EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Width(sidebarWidth), GUILayout.ExpandHeight(true));

        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("カテゴリ・階層", EditorStyles.boldLabel, GUILayout.MinWidth(60));
        if (GUILayout.Button("全展開", EditorStyles.miniButtonLeft, GUILayout.Width(44)))
        {
            ExpandAllFolders();
        }
        if (GUILayout.Button("全折畳", EditorStyles.miniButtonRight, GUILayout.Width(44)))
        {
            CollapseAllFolders();
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(2);

        leftScrollPos = EditorGUILayout.BeginScrollView(leftScrollPos);

        // 「すべて表示」行（カスタムRect描画で左右クリック分離）
        DrawCustomTreeRow(
            displayLabel: "📁 すべて表示",
            tooltip: "すべてのカテゴリのファイルを表示します",
            folderRelPath: "",
            depth: 0,
            hasChildren: false,
            isExpanded: false,
            isActive: string.IsNullOrEmpty(selectedFolderFilter),
            isAllRow: true
        );

        // ルート直下インライン作成ボックス
        if (inlineEditMode == "create_root_folder")
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Space(16f);
            DrawInlineEditBox(newName =>
            {
                CreateSubFolderInTarget("", newName);
            });
            EditorGUILayout.EndHorizontal();
        }

        // 各フォルダ行
        foreach (string folder in allFolders)
        {
            if (!IsFolderVisibleInTree(folder)) continue;

            int depth = folder.Count(c => c == '/');
            string label = folder.Split('/').Last();
            bool hasChildren = foldersWithChildren.Contains(folder);
            bool isExpanded = expandedFolders.Contains(folder);
            bool isActive = string.Equals(selectedFolderFilter, folder, StringComparison.OrdinalIgnoreCase);

            if (inlineEditMode == "rename_folder" && string.Equals(inlineEditTarget, folder, StringComparison.OrdinalIgnoreCase))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space(depth * 14f + 16f);
                DrawInlineEditBox(newName =>
                {
                    RenameFolder(folder, newName);
                });
                EditorGUILayout.EndHorizontal();
            }
            else
            {
                DrawCustomTreeRow(
                    displayLabel: (depth == 0 ? "📂 " : "📁 ") + label,
                    tooltip: $"{folder}\n左クリック: 中身を表示 / 右クリック: メニュー",
                    folderRelPath: folder,
                    depth: depth,
                    hasChildren: hasChildren,
                    isExpanded: isExpanded,
                    isActive: isActive,
                    isAllRow: false
                );
            }

            // サブフォルダその場新規作成入力ボックス
            if (inlineEditMode == "create_subfolder" && string.Equals(inlineEditTarget, folder, StringComparison.OrdinalIgnoreCase))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space((depth + 1) * 14f + 16f);
                DrawInlineEditBox(newSub =>
                {
                    CreateSubFolderInTarget(folder, newSub);
                });
                EditorGUILayout.EndHorizontal();
            }
        }

        EditorGUILayout.EndScrollView();

        // 左ツリーの空白スペース右クリックでミニメニュー表示
        Event e = Event.current;
        if (e.type == EventType.ContextClick && sidebarRect.Contains(e.mousePosition))
        {
            PopupWindow.Show(new Rect(e.mousePosition, Vector2.zero), new HierarchyEmptyPopup(this));
            e.Use();
        }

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
            string target = selectedFolderFilter;
            EditorApplication.delayCall += () => DeleteFolderWithConfirmation(target);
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

    private void DrawCustomTreeRow(string displayLabel, string tooltip, string folderRelPath, int depth, bool hasChildren, bool isExpanded, bool isActive, bool isAllRow)
    {
        Rect rowRect = EditorGUILayout.GetControlRect(false, 22f);
        Event e = Event.current;
        bool isHovered = rowRect.Contains(e.mousePosition);

        // ドラッグ＆ドロップ受け入れ判定
        bool isDropTarget = false;
        string dragType = DragAndDrop.GetGenericData("SPB_DragType") as string;
        if (!isAllRow && !string.IsNullOrEmpty(dragType) && isHovered)
        {
            if (dragType == "Assets")
            {
                isDropTarget = true;
            }
            else if (dragType == "Folder")
            {
                string draggedFolder = DragAndDrop.GetGenericData("SPB_Folder") as string;
                if (!string.IsNullOrEmpty(draggedFolder) &&
                    !draggedFolder.Equals(folderRelPath, StringComparison.OrdinalIgnoreCase) &&
                    !folderRelPath.StartsWith(draggedFolder + "/", StringComparison.OrdinalIgnoreCase))
                {
                    isDropTarget = true;
                }
            }
        }

        // 行背景の描画（ドロップ先ハイライト / 選択中 / ホバー）
        if (isHovered)
        {
            nextHoveredTreeFolder = isAllRow ? "__ALL__" : folderRelPath;
        }

        if (isDropTarget)
        {
            EditorGUI.DrawRect(rowRect, new Color(0.25f, 0.65f, 0.95f, 0.45f));
        }
        else if (isActive)
        {
            EditorGUI.DrawRect(rowRect, new Color(0.24f, 0.50f, 0.85f, 0.85f));
        }
        else if (isHovered)
        {
            EditorGUI.DrawRect(rowRect, new Color(1f, 1f, 1f, 0.08f));
        }

        float indent = depth * 14f;
        Rect arrowRect = new Rect(rowRect.x + indent + 2f, rowRect.y + 2f, 16f, 18f);
        Rect labelRect = new Rect(rowRect.x + indent + 18f, rowRect.y + 1f, Mathf.Max(20f, rowRect.width - indent - 20f), 20f);

        if (hasChildren)
        {
            var arrowStyle = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleCenter };
            GUI.Label(arrowRect, isExpanded ? "▼" : "▶", arrowStyle);
        }

        var textStyle = new GUIStyle(EditorStyles.label)
        {
            alignment = TextAnchor.MiddleLeft,
            clipping = TextClipping.Clip,
            fontStyle = isActive ? FontStyle.Bold : FontStyle.Normal
        };
        if (isActive) textStyle.normal.textColor = Color.white;
        GUI.Label(labelRect, new GUIContent(displayLabel, tooltip), textStyle);

        // ドロップ実行処理
        if (isDropTarget)
        {
            if (e.type == EventType.DragUpdated)
            {
                DragAndDrop.visualMode = DragAndDropVisualMode.Move;
                e.Use();
            }
            else if (e.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                if (dragType == "Assets")
                {
                    var assets = DragAndDrop.GetGenericData("SPB_Assets") as List<AssetEntry>;
                    if (assets != null && assets.Count > 0)
                    {
                        EditorApplication.delayCall += () => MoveEntriesToFolder(assets, folderRelPath);
                    }
                }
                else if (dragType == "Folder")
                {
                    string draggedFolder = DragAndDrop.GetGenericData("SPB_Folder") as string;
                    if (!string.IsNullOrEmpty(draggedFolder))
                    {
                        EditorApplication.delayCall += () => MoveFolderToDestination(draggedFolder, folderRelPath);
                    }
                }
                e.Use();
            }
        }

        // 左クリック（選択・矢印開閉・ダブルクリック開閉）と 右クリック（ミニメニュー）の完全分離
        if (isHovered)
        {
            if (e.type == EventType.MouseDown && e.button == 0)
            {
                GUI.FocusControl(null);
                if (!isAllRow && hasChildren && arrowRect.Contains(e.mousePosition))
                {
                    if (isExpanded) expandedFolders.Remove(folderRelPath);
                    else expandedFolders.Add(folderRelPath);
                }
                else if (!isAllRow && e.clickCount == 2 && hasChildren)
                {
                    if (isExpanded) expandedFolders.Remove(folderRelPath);
                    else expandedFolders.Add(folderRelPath);
                }
                else
                {
                    selectedFolderFilter = isAllRow ? "" : folderRelPath;
                    bool isDefaultRoot = DefaultCategoryFolders.Any(c => c.Equals(folderRelPath, StringComparison.OrdinalIgnoreCase));
                    if (!isAllRow && !isDefaultRoot)
                    {
                        isPotentialDrag = true;
                        mouseDownPos = e.mousePosition;
                        dragSourceType = "Folder";
                        dragFolderPayload = folderRelPath;
                    }
                }
                e.Use();
                Repaint();
            }
            else if (!isAllRow && e.type == EventType.ContextClick)
            {
                // 右クリック時は選択中の表示ビューを勝手に変えず、対象フォルダのミニ操作カードのみを開く
                PopupWindow.Show(new Rect(e.mousePosition, Vector2.zero), new FolderActionPopup(this, folderRelPath));
                e.Use();
            }
        }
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
        SaveCatalogJson();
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
            if (string.Equals(selectedFolderFilter, folderRelPath, StringComparison.OrdinalIgnoreCase))
            {
                string parentRel = folderRelPath.Contains("/") ? folderRelPath.Substring(0, folderRelPath.LastIndexOf('/')) : "";
                selectedFolderFilter = string.IsNullOrEmpty(parentRel) ? newName : parentRel + "/" + newName;
            }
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

    private void DrawBreadcrumbBar()
    {
        EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

        if (GUILayout.Button("🏠 すべて", EditorStyles.toolbarButton, GUILayout.Width(64)))
        {
            selectedFolderFilter = "";
        }

        if (!string.IsNullOrEmpty(selectedFolderFilter))
        {
            string[] parts = selectedFolderFilter.Split('/');
            string accum = "";
            for (int i = 0; i < parts.Length; i++)
            {
                GUILayout.Label(">", EditorStyles.miniLabel, GUILayout.Width(12));
                accum = i == 0 ? parts[i] : accum + "/" + parts[i];
                string targetPath = accum;

                Rect segRect = GUILayoutUtility.GetRect(new GUIContent(parts[i]), EditorStyles.toolbarButton);
                string dragType = DragAndDrop.GetGenericData("SPB_DragType") as string;
                if (dragType == "Assets" && segRect.Contains(Event.current.mousePosition))
                {
                    EditorGUI.DrawRect(segRect, new Color(0.25f, 0.65f, 0.95f, 0.45f));
                    if (Event.current.type == EventType.DragUpdated)
                    {
                        DragAndDrop.visualMode = DragAndDropVisualMode.Move;
                        Event.current.Use();
                    }
                    else if (Event.current.type == EventType.DragPerform)
                    {
                        DragAndDrop.AcceptDrag();
                        var assets = DragAndDrop.GetGenericData("SPB_Assets") as List<AssetEntry>;
                        if (assets != null && assets.Count > 0)
                        {
                            EditorApplication.delayCall += () => MoveEntriesToFolder(assets, targetPath);
                        }
                        Event.current.Use();
                    }
                }

                if (GUI.Button(segRect, parts[i], EditorStyles.toolbarButton))
                {
                    selectedFolderFilter = targetPath;
                }
            }
        }

        GUILayout.FlexibleSpace();
        EditorGUILayout.LabelField($"カタログ: {catalog.entries.Count} 件", EditorStyles.miniLabel, GUILayout.Width(105));
        EditorGUILayout.EndHorizontal();
    }

    private void DrawRightGridArea()
    {
        var filtered = FilterEntries();

        Rect rightAreaRect = EditorGUILayout.BeginVertical(GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
        DrawBreadcrumbBar();

        rightScrollPos = EditorGUILayout.BeginScrollView(rightScrollPos);

        if (filtered.Count == 0)
        {
            EditorGUILayout.HelpBox("このフォルダにはまだアセットがありません。\n右上の「📥 ダウンロードZIP展開」からZIPを取り込むか、左のツリーから別のフォルダを選んでください。", MessageType.Info);
        }
        else
        {
            float spacing = 6f;
            float scrollbarMargin = 18f;
            float availableWidth = Mathf.Max(120f, position.width - sidebarWidth - 22f - scrollbarMargin);
            int columns = Mathf.Max(1, Mathf.FloorToInt((availableWidth + spacing) / (cardWidth + spacing)));
            float actualCardWidth = Mathf.Floor((availableWidth - spacing * (columns - 1)) / columns);
            float thumbWidth = Mathf.Max(48f, actualCardWidth - 14f);
            float thumbHeight = Mathf.Max(48f, thumbWidth * 0.85f);
            float actualCardHeight = thumbHeight + 82f;
            float rowHeight = actualCardHeight + spacing;
            int totalRows = Mathf.CeilToInt((float)filtered.Count / columns);

            if (Event.current.type == EventType.Layout)
            {
                int first = Mathf.Max(0, Mathf.FloorToInt(rightScrollPos.y / rowHeight) - 1);
                int visibleCount = Mathf.CeilToInt(rightScrollViewHeight / rowHeight) + 2;
                int last = Mathf.Min(totalRows - 1, first + visibleCount);
                cachedFirstVisibleRow = first;
                cachedLastVisibleRow = last;
            }

            int startRow = Mathf.Clamp(cachedFirstVisibleRow, 0, Mathf.Max(0, totalRows - 1));
            int endRow = Mathf.Clamp(cachedLastVisibleRow, startRow - 1, totalRows - 1);

            if (startRow > 0)
            {
                GUILayout.Space(startRow * rowHeight);
            }

            for (int row = startRow; row <= endRow; row++)
            {
                int startIndex = row * columns;
                EditorGUILayout.BeginHorizontal();
                for (int c = 0; c < columns && (startIndex + c) < filtered.Count; c++)
                {
                    if (c > 0) GUILayout.Space(spacing);
                    DrawAssetCard(filtered[startIndex + c], filtered, actualCardWidth, actualCardHeight, thumbWidth, thumbHeight);
                }
                EditorGUILayout.EndHorizontal();
                GUILayout.Space(spacing);
            }

            int remainingRows = (totalRows - 1) - endRow;
            if (remainingRows > 0)
            {
                GUILayout.Space(remainingRows * rowHeight);
            }
        }

        EditorGUILayout.EndScrollView();
        EditorGUILayout.EndVertical();

        if (Event.current.type == EventType.Repaint && rightAreaRect.height > 20f)
        {
            rightScrollViewHeight = Mathf.Max(150f, rightAreaRect.height - 26f);
        }

        // 右一覧の空白スペース右クリックでミニメニュー表示
        Event e = Event.current;
        if (e.type == EventType.ContextClick && rightAreaRect.Contains(e.mousePosition))
        {
            PopupWindow.Show(new Rect(e.mousePosition, Vector2.zero), new GridEmptyPopup(this, selectedFolderFilter));
            e.Use();
        }
    }

    private void DrawAssetCard(AssetEntry entry, List<AssetEntry> visibleList, float width, float height, float thumbWidth, float thumbHeight)
    {
        bool isSelected = selectedPaths.Contains(entry.relativePath);
        bool isImported = IsAlreadyImported(entry);

        var cardBoxStyle = new GUIStyle("box")
        {
            margin = new RectOffset(0, 0, 0, 0)
        };

        GUI.backgroundColor = isSelected ? new Color(0.35f, 0.65f, 1f) : new Color(0.88f, 0.88f, 0.88f);
        Rect cardRect = EditorGUILayout.BeginVertical(cardBoxStyle, GUILayout.Width(width), GUILayout.Height(height));
        GUI.backgroundColor = Color.white;

        Rect headerRect = EditorGUILayout.BeginHorizontal();
        bool nextSelected = EditorGUILayout.Toggle(isSelected, GUILayout.Width(18));
        if (nextSelected != isSelected)
        {
            if (nextSelected) selectedPaths.Add(entry.relativePath);
            else selectedPaths.Remove(entry.relativePath);
            lastClickedAssetPath = entry.relativePath;
        }

        GUI.contentColor = GetBadgeColor(entry.extension);
        EditorGUILayout.LabelField(GetShortBadgeLabel(entry.extension), EditorStyles.boldLabel, GUILayout.MinWidth(28f), GUILayout.ExpandWidth(true));
        GUI.contentColor = Color.white;

        if (isImported)
        {
            GUI.contentColor = new Color(0.4f, 0.95f, 0.5f);
            EditorGUILayout.LabelField("済", EditorStyles.boldLabel, GUILayout.Width(20));
            GUI.contentColor = Color.white;
        }
        EditorGUILayout.EndHorizontal();

        Rect thumbRect = GUILayoutUtility.GetRect(thumbWidth, thumbHeight, GUILayout.Width(thumbWidth), GUILayout.Height(thumbHeight));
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
                fontSize = Mathf.Clamp(Mathf.RoundToInt(thumbWidth * 0.11f), 11, 18)
            };
            GUI.contentColor = GetBadgeColor(entry.extension);
            GUI.Label(thumbRect, GetShortBadgeLabel(entry.extension), centerStyle);
            GUI.contentColor = Color.white;
        }

        // ファイル名表示 または その場（インライン）リネーム入力
        if (inlineEditMode == "rename_asset" && string.Equals(inlineEditTarget, entry.relativePath, StringComparison.OrdinalIgnoreCase))
        {
            DrawInlineEditBox(newBaseName =>
            {
                RenameAssetFile(entry, newBaseName);
            });
        }
        else
        {
            var nameStyle = new GUIStyle(EditorStyles.label) { clipping = TextClipping.Clip };
            EditorGUILayout.LabelField(new GUIContent(entry.fileName, entry.relativePath), nameStyle, GUILayout.MaxWidth(thumbWidth));
        }

        var miniInfoStyle = new GUIStyle(EditorStyles.miniLabel) { clipping = TextClipping.Clip };
        EditorGUILayout.LabelField(new GUIContent($"{entry.folderPath} ({FormatSize(entry.fileSize)})", entry.folderPath), miniInfoStyle, GUILayout.MaxWidth(thumbWidth));

        if (GUILayout.Button("コピー導入", GUILayout.Height(20)))
        {
            ImportEntries(new List<AssetEntry> { entry });
        }

        EditorGUILayout.EndVertical();

        Event e = Event.current;
        if (cardRect.Contains(e.mousePosition))
        {
            // 左クリック選択（Ctrl・Shift範囲選択対応・複数選択維持）＋ ドラッグ準備
            if (e.type == EventType.MouseDown && e.button == 0)
            {
                GUI.FocusControl(null);
                bool clickedHeaderToggleZone = headerRect.Contains(e.mousePosition);
                bool keepMultiSelection = selectedPaths.Count >= 2 ||
                    (selectedPaths.Count == 1 && !visibleList.Any(x => selectedPaths.Contains(x.relativePath)));

                if (e.control || e.command || clickedHeaderToggleZone)
                {
                    if (selectedPaths.Contains(entry.relativePath)) selectedPaths.Remove(entry.relativePath);
                    else selectedPaths.Add(entry.relativePath);
                    lastClickedAssetPath = entry.relativePath;
                }
                else if (e.shift && !string.IsNullOrEmpty(lastClickedAssetPath))
                {
                    int idxA = visibleList.FindIndex(x => x.relativePath == lastClickedAssetPath);
                    int idxB = visibleList.FindIndex(x => x.relativePath == entry.relativePath);
                    if (idxA >= 0 && idxB >= 0)
                    {
                        int min = Mathf.Min(idxA, idxB);
                        int max = Mathf.Max(idxA, idxB);
                        for (int k = min; k <= max; k++) selectedPaths.Add(visibleList[k].relativePath);
                    }
                }
                else if (keepMultiSelection)
                {
                    if (!selectedPaths.Contains(entry.relativePath))
                    {
                        selectedPaths.Add(entry.relativePath);
                    }
                    lastClickedAssetPath = entry.relativePath;
                }
                else
                {
                    if (!selectedPaths.Contains(entry.relativePath))
                    {
                        selectedPaths.Clear();
                        selectedPaths.Add(entry.relativePath);
                    }
                    else if (selectedPaths.Count == 1)
                    {
                        // 単一選択中を再クリックしたら解除
                        selectedPaths.Remove(entry.relativePath);
                    }
                    lastClickedAssetPath = entry.relativePath;
                }

                // ドラッグ対象をセット
                var dragList = selectedPaths.Contains(entry.relativePath) && selectedPaths.Count > 0
                    ? catalog.entries.Where(x => selectedPaths.Contains(x.relativePath)).ToList()
                    : new List<AssetEntry> { entry };

                isPotentialDrag = true;
                mouseDownPos = e.mousePosition;
                dragSourceType = "Assets";
                dragAssetPayload = dragList;

                e.Use();
                Repaint();
            }
            // 右クリックでミニ操作カードを表示
            else if (e.type == EventType.ContextClick)
            {
                List<AssetEntry> targets;
                if (selectedPaths.Contains(entry.relativePath) && selectedPaths.Count > 1)
                {
                    targets = catalog.entries.Where(x => selectedPaths.Contains(x.relativePath)).ToList();
                }
                else
                {
                    targets = new List<AssetEntry> { entry };
                }

                PopupWindow.Show(new Rect(e.mousePosition, Vector2.zero), new AssetActionPopup(this, targets, entry));
                e.Use();
            }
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
        if (cachedFilterRevision == catalogRevision &&
            string.Equals(cachedFilterFolder, selectedFolderFilter, StringComparison.Ordinal) &&
            string.Equals(cachedFilterQuery, searchQuery, StringComparison.Ordinal) &&
            cachedFilterCategory == selectedCategoryTab &&
            cachedFilteredEntries != null)
        {
            return cachedFilteredEntries;
        }

        string q = (searchQuery ?? "").ToLowerInvariant();
        cachedFilteredEntries = catalog.entries.Where(e =>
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

        cachedFilterRevision = catalogRevision;
        cachedFilterFolder = selectedFolderFilter;
        cachedFilterQuery = searchQuery;
        cachedFilterCategory = selectedCategoryTab;
        return cachedFilteredEntries;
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
                importedRelPathCache.Add(entry.relativePath.Replace('\\', '/'));
                needRefresh = true;
            }
        }

        if (needRefresh)
        {
            AssetDatabase.Refresh();
        }
    }

    private void RefreshImportedCache()
    {
        importedRelPathCache.Clear();
        if (!Directory.Exists(ImportDestRoot)) return;

        try
        {
            string fullImportRoot = Path.GetFullPath(ImportDestRoot);
            foreach (string file in Directory.GetFiles(ImportDestRoot, "*.*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                string fullFile = Path.GetFullPath(file);
                if (fullFile.Length > fullImportRoot.Length)
                {
                    string rel = fullFile.Substring(fullImportRoot.Length).TrimStart('\\', '/').Replace('\\', '/');
                    importedRelPathCache.Add(rel);
                }
            }
        }
        catch { }
    }

    private bool IsAlreadyImported(AssetEntry entry)
    {
        if (importedHistory.Contains(entry.relativePath)) return true;
        if (entry.extension != ".unitypackage")
        {
            return importedRelPathCache.Contains(entry.relativePath.Replace('\\', '/'));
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
// アセットカード右クリック用 ミニ操作カード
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

        EditorGUILayout.BeginHorizontal();
        GUI.backgroundColor = new Color(0.35f, 0.78f, 0.48f);
        if (GUILayout.Button("コピー導入", GUILayout.Height(24)))
        {
            editorWindow.Close();
            EditorApplication.delayCall += () => browser.ImportEntries(targets);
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

        GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
        if (GUILayout.Button("共通フォルダから削除...", GUILayout.Height(22)))
        {
            editorWindow.Close();
            EditorApplication.delayCall += () => browser.DeleteEntriesWithConfirmation(targets);
            return;
        }
        GUI.backgroundColor = Color.white;

        EditorGUILayout.EndVertical();
    }

    private void ExecuteMove(string destinationFolder)
    {
        if (moveParentFolder && CanMoveParentFolder())
        {
            EditorApplication.delayCall += () => browser.MoveFolderToDestination(primaryEntry.folderPath, destinationFolder);
        }
        else
        {
            EditorApplication.delayCall += () => browser.MoveEntriesToFolder(targets, destinationFolder);
        }
    }
}

// =============================================================================
// 左フォルダツリー行右クリック用 ミニ操作カード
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
                        EditorApplication.delayCall += () => browser.MoveFolderToDestination(folderRelPath, cat);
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
                    EditorApplication.delayCall += () => browser.MoveFolderToDestination(folderRelPath, dest);
                    return;
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.Space(4);
            GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
            if (GUILayout.Button("フォルダを削除...", GUILayout.Height(22)))
            {
                editorWindow.Close();
                EditorApplication.delayCall += () => browser.DeleteFolderWithConfirmation(folderRelPath);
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

// =============================================================================
// 左ツリー空白スペース右クリック用 ミニメニュー
// =============================================================================
public class HierarchyEmptyPopup : PopupWindowContent
{
    private readonly SharedPackageBrowser browser;

    public HierarchyEmptyPopup(SharedPackageBrowser browser)
    {
        this.browser = browser;
    }

    public override Vector2 GetWindowSize() => new Vector2(215f, 128f);

    public override void OnGUI(Rect rect)
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        EditorGUILayout.LabelField("カテゴリ・階層メニュー", EditorStyles.boldLabel);

        GUI.backgroundColor = new Color(0.45f, 0.85f, 0.55f);
        if (GUILayout.Button("+ 新しいルートフォルダを作成", GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.StartInlineEdit("create_root_folder", "", "");
            return;
        }
        GUI.backgroundColor = Color.white;

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("すべて展開", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.ExpandAllFolders();
            return;
        }
        if (GUILayout.Button("すべて折りたたむ", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.CollapseAllFolders();
            return;
        }
        EditorGUILayout.EndHorizontal();

        if (GUILayout.Button("Explorerで共通フォルダを開く", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.OpenFolderInExplorer("");
            return;
        }

        EditorGUILayout.EndVertical();
    }
}

// =============================================================================
// 右一覧空白スペース右クリック用 ミニメニュー
// =============================================================================
public class GridEmptyPopup : PopupWindowContent
{
    private readonly SharedPackageBrowser browser;
    private readonly string currentFolder;

    public GridEmptyPopup(SharedPackageBrowser browser, string currentFolder)
    {
        this.browser = browser;
        this.currentFolder = currentFolder;
    }

    public override Vector2 GetWindowSize() => new Vector2(226f, 156f);

    public override void OnGUI(Rect rect)
    {
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        string title = string.IsNullOrEmpty(currentFolder) ? "すべて表示 (全体)" : currentFolder.Split('/').Last();
        EditorGUILayout.LabelField($"📂 {title}", EditorStyles.boldLabel);

        GUI.backgroundColor = new Color(0.55f, 0.85f, 1f);
        if (GUILayout.Button("📥 ダウンロードZIP展開する", GUILayout.Height(24)))
        {
            editorWindow.Close();
            browser.SwitchToZipOrganizerMode(true);
            return;
        }
        GUI.backgroundColor = Color.white;

        if (GUILayout.Button("+ この場所に新規フォルダ作成", GUILayout.Height(22)))
        {
            editorWindow.Close();
            if (string.IsNullOrEmpty(currentFolder))
                browser.StartInlineEdit("create_root_folder", "", "");
            else
                browser.StartInlineEdit("create_subfolder", currentFolder, "");
            return;
        }

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("すべて選択", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.SelectAllVisibleEntries();
            return;
        }
        if (GUILayout.Button("選択解除", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.ClearSelection();
            return;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("カタログ更新", GUILayout.Height(22)))
        {
            editorWindow.Close();
            EditorApplication.delayCall += () =>
            {
                browser.ClearThumbnailCache();
                browser.BuildAndSaveCatalog(preserveExpandedState: true);
                browser.Repaint();
            };
            return;
        }
        if (GUILayout.Button("Explorerで開く", GUILayout.Height(22)))
        {
            editorWindow.Close();
            browser.OpenFolderInExplorer(currentFolder);
            return;
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.EndVertical();
    }
}

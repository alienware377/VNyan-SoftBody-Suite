using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

// Builds SoftDent.vnobj headlessly (Unity 2022.3, SoftDent.dll in Assets/Plugins):
//   Unity.exe -batchmode -quit -nographics -projectPath <proj> -executeMethod SoftDentBuild.Build
//
// The window is built at runtime; the bundle only carries:
//   * VNyanTemp.prefab: the autostart object with the plugin component (addressable "vnyanitem")
//   * SoftDentWindow.prefab: an empty panel VNyan parents into its UI canvas
public static class SoftDentBuild
{
    const string Starter = "Assets/VNyanTemp.prefab";   // file name must be VNyanTemp (root name)
    const string WindowPath = "Assets/SoftDentWindow.prefab";

    public static void Build()
    {
        GameObject window = BuildWindow();
        var go = new GameObject("VNyanTemp");
        var plugin = go.AddComponent<SoftDent.SoftDentPlugin>();
        plugin.windowPrefab = window;
        GameObject starter = PrefabUtility.SaveAsPrefabAsset(go, Starter);
        Object.DestroyImmediate(go);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        if (starter == null) { Debug.LogError("[SoftDentBuild] starter prefab failed"); EditorApplication.Exit(2); return; }

        var abb = new AssetBundleBuild
        {
            assetBundleName = "softdent",
            assetNames = new[] { Starter },
            addressableNames = new[] { "vnyanitem" }
        };
        Directory.CreateDirectory("AssetBundles");
        AssetBundleManifest m = BuildPipeline.BuildAssetBundles("AssetBundles", new[] { abb },
            BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64);
        if (m == null) { Debug.LogError("[SoftDentBuild] BuildAssetBundles returned null"); EditorApplication.Exit(2); return; }
        string final = Path.Combine("AssetBundles", "SoftDent.vnobj");
        if (File.Exists(final)) File.Delete(final);
        File.Copy(Path.Combine("AssetBundles", "softdent"), final);
        Debug.Log("[SoftDentBuild] wrote " + final);
        EditorApplication.Exit(0);
    }

    static GameObject BuildWindow()
    {
        var root = new GameObject("SoftDentWindow", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        var rt = root.GetComponent<RectTransform>();
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
        rt.sizeDelta = new Vector2(470, 620);
        root.GetComponent<Image>().color = new Color(0.13f, 0.13f, 0.15f, 0.97f);
        root.AddComponent<SoftDent.WindowDrag>();
        GameObject asset = PrefabUtility.SaveAsPrefabAsset(root, WindowPath);
        Object.DestroyImmediate(root);
        return asset;
    }
}

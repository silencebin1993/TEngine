using System.IO;
using BinGames.PresentationLab.ArtPreview;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 创建并打开美术资源单机精细检视与群体性能测试场景的编辑器菜单入口。
    /// </summary>
    public static class ArtPreviewSceneMenu
    {
        public const string ScenePath = "Assets/PresentationLab/Scenes/ArtPreview.unity";

        /// <summary>
        /// 若 ArtPreview.unity 已存在则直接打开，否则新建后打开。
        /// </summary>
        [MenuItem("BinGames/功能美术/打开美术资源预览与性能场景", false, 55)]
        public static void OpenOrCreateArtPreviewScene()
        {
            if (File.Exists(ScenePath))
            {
                if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
                }
                return;
            }

            CreateAndSaveScene();
        }

        /// <summary>
        /// 强制重建并覆盖干净的 ArtPreview.unity。
        /// </summary>
        [MenuItem("BinGames/功能美术/重建美术资源预览场景", false, 56)]
        public static void RebuildArtPreviewScene()
        {
            CreateAndSaveScene();
        }

        private static void CreateAndSaveScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            string dir = Path.GetDirectoryName(ScenePath)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(dir) && !AssetDatabase.IsValidFolder(dir))
            {
                Directory.CreateDirectory(dir);
                AssetDatabase.Refresh();
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 主相机（供预览舞台控制轨道角度与渲染）
            var camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            var cam = camGo.AddComponent<Camera>();
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 600f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.14f, 0.155f, 0.175f, 1f);
            cam.transform.position = new Vector3(-1.8f, 1.45f, -1.8f);
            cam.transform.LookAt(new Vector3(0f, 0.3f, 0f));

            // 预览与群体性能测试舞台控制器
            var stageGo = new GameObject("ArtPreviewStage");
            var controller = stageGo.AddComponent<ArtPreviewStageController>();
            controller.Mode = PreviewMode.SingleInspect;
            controller.MountDefaultTurret = true;
            controller.AnimateParts = true;
            controller.ShowSockets = true;
            controller.ShowGrid = true;

            // 中性冷暖平衡三色环境光，避免金属暗面死黑
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.55f, 0.60f, 0.68f);
            RenderSettings.ambientEquatorColor = new Color(0.42f, 0.44f, 0.48f);
            RenderSettings.ambientGroundColor = new Color(0.24f, 0.24f, 0.26f);

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.Refresh();
        }
    }
}

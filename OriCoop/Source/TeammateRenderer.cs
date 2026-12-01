using System;
using System.Collections.Generic;
using UnityEngine;

namespace OriCoop
{
    internal sealed class TeammateRenderer : IDisposable
    {
        private readonly Color tint;
        private readonly Dictionary<Guid, Atlas> atlasByFrame = new Dictionary<Guid, Atlas>();
        private GameObject avatar;
        private Mesh mesh;
        private MeshFilter filter;
        private MeshRenderer renderer;
        private Material material;
        private AtlasSpriteTextureBinder binder;
        private Guid shownScene, shownSprite;
        private float nextAtlasScan;

        public TeammateRenderer(Color tint)
        {
            this.tint = tint;
        }

        public void Hide()
        {
            if (renderer) renderer.enabled = false;
        }

        public void Render(SeinCharacter local, PlayerFrame frame, float frameAge)
        {
            var visuals = local.PlatformBehaviour.Visuals;
            if (!avatar && !Initialize(visuals)) return;
            if (shownSprite != frame.Sprite)
            {
                Atlas atlas = FindAtlas(frame.Sprite);
                if (!atlas || !atlas.Texture)
                {
                    Hide();
                    return;
                }
                AtlasSpriteTexture texture = atlas.FindAtlasSprite(new MoonGuid(frame.Sprite.ToByteArray()));
                if (texture == null)
                {
                    Hide();
                    return;
                }
                binder.BindTo(filter, material, atlas, atlas.ScreenMode, texture);
                shownSprite = frame.Sprite;
            }

            float extrapolation = Mathf.Min(frameAge, 0.075f);
            var target = new Vector3(frame.X + frame.OffsetX + frame.Vx * extrapolation,
                frame.Y + frame.OffsetY + frame.Vy * extrapolation, frame.Z + frame.OffsetZ);
            bool snap = !renderer.enabled || shownScene != frame.Scene || (avatar.transform.position - target).sqrMagnitude > 625f;
            float blend = snap ? 1f : 1f - Mathf.Exp(-24f * Time.unscaledDeltaTime);
            avatar.transform.position = Vector3.Lerp(avatar.transform.position, target, blend);
            avatar.transform.rotation = new Quaternion(frame.RotationX, frame.RotationY, frame.RotationZ, frame.RotationW);
            avatar.transform.localScale = new Vector3(frame.ScaleX, frame.ScaleY, frame.ScaleZ);
            shownScene = frame.Scene;
            renderer.enabled = true;
        }

        private bool Initialize(CharacterVisuals visuals)
        {
            if (!visuals.SpriteRenderer || !visuals.SpriteRenderer.sharedMaterial || !visuals.Animation || !visuals.Animation.Animator)
                return false;
            avatar = new GameObject("Co-op teammate (visual only)");
            UnityEngine.Object.DontDestroyOnLoad(avatar);
            avatar.layer = visuals.SpriteRenderer.gameObject.layer;
            mesh = new Mesh { name = "Co-op teammate sprite" };
            filter = avatar.AddComponent<MeshFilter>();
            renderer = avatar.AddComponent<MeshRenderer>();
            renderer.enabled = false;
            material = new Material(visuals.SpriteRenderer.sharedMaterial);
            if (material.HasProperty("_Color")) material.color = tint;
            renderer.sharedMaterial = material;
            renderer.sortingLayerID = visuals.SpriteRenderer.sortingLayerID;
            renderer.sortingOrder = visuals.SpriteRenderer.sortingOrder - 1;
            var animator = visuals.Animation.Animator;
            binder = new AtlasSpriteTextureBinder(animator.MeshSettings, animator.UseSpriteSpaceUvs, mesh);
            return true;
        }

        private Atlas FindAtlas(Guid frame)
        {
            Atlas atlas;
            if (atlasByFrame.TryGetValue(frame, out atlas) && atlas && atlas.Texture) return atlas;
            float now = Time.realtimeSinceStartup;
            if (now < nextAtlasScan) return null;
            nextAtlasScan = now + 1f;
            atlasByFrame.Clear();
            foreach (Atlas candidate in Resources.FindObjectsOfTypeAll(typeof(Atlas)))
            {
                if (!candidate.Texture) continue;
                foreach (var sprite in candidate.SpriteTextures)
                    atlasByFrame[new Guid(sprite.Guid.ToByteArray())] = candidate;
            }
            atlasByFrame.TryGetValue(frame, out atlas);
            return atlas;
        }

        public void Dispose()
        {
            if (avatar) UnityEngine.Object.Destroy(avatar);
            if (mesh) UnityEngine.Object.Destroy(mesh);
            if (material) UnityEngine.Object.Destroy(material);
        }
    }
}

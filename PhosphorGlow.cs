using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace TraditionalRWR
{
    // Phosphor glow for the scope and billboard, in the spirit of 0.35's Physical HUD
    // "Unified Phosphor Glow" (a soft multi-radius bloom around a bright
    // core). The HUD does it with a render-texture blur pass; a UI canvas
    // overlay can't use that, so this fakes the same halo on the mesh
    // itself: each graphic's geometry is re-emitted as a ring of faint,
    // offset copies (two radii) drawn underneath the crisp original. Cheap
    // -- a few hundred quads/glyphs at most -- and it follows every color,
    // alpha and fade change automatically, since those already rebuild the
    // graphic's mesh.
    [DisallowMultipleComponent]
    internal sealed class PhosphorGlow : BaseMeshEffect
    {
        // Set from Plugin.Awake() ("RWR Theme" section). Version bumps
        // whenever either changes so RwrScopeController can re-dirty every
        // glowing graphic once instead of polling settings per mesh build.
        public static bool Enabled = true;
        public static float Intensity = 1f;
        public static int SettingsVersion;

        // Canvas units, in the graphic's own local space (so it scales with
        // the scope). Inner ring tight and brighter, outer ring wide and dim.
        private const float InnerRadius = 1.25f;
        private const float OuterRadius = 3f;
        private const int InnerSamples = 8;
        private const int OuterSamples = 12;
        private const float InnerAlpha = 0.1f;
        private const float OuterAlpha = 0.05f;

        private static readonly Vector2[] InnerOffsets = BuildRing(InnerRadius, InnerSamples, 0f);
        // Rotated half a step so the outer copies fill the gaps between the
        // inner ones instead of stacking on the same spokes.
        private static readonly Vector2[] OuterOffsets = BuildRing(OuterRadius, OuterSamples, 0.5f);

        private static readonly List<UIVertex> Source = new List<UIVertex>(256);
        private static readonly List<UIVertex> Output = new List<UIVertex>(256 * (1 + InnerSamples + OuterSamples));

        private static Vector2[] BuildRing(float radius, int samples, float phase)
        {
            Vector2[] offsets = new Vector2[samples];
            for (int i = 0; i < samples; i++)
            {
                float angle = (i + phase) / samples * Mathf.PI * 2f;
                offsets[i] = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
            }
            return offsets;
        }

        public override void ModifyMesh(VertexHelper vh)
        {
            if (!IsActive() || !Enabled || Intensity <= 0f || vh.currentVertCount == 0)
            {
                return;
            }

            Source.Clear();
            vh.GetUIVertexStream(Source);

            // Phosphor only glows where it's lit: an all-black graphic (an
            // unlit billboard light, the cold-start ring) gets no halo.
            bool anyLit = false;
            for (int i = 0; i < Source.Count; i++)
            {
                Color32 c = Source[i].color;
                if (c.a > 0 && (c.r > 0 || c.g > 0 || c.b > 0))
                {
                    anyLit = true;
                    break;
                }
            }
            if (!anyLit)
            {
                Source.Clear();
                return;
            }

            Output.Clear();
            AppendCopies(InnerOffsets, InnerAlpha * Intensity);
            AppendCopies(OuterOffsets, OuterAlpha * Intensity);
            // Original last, so the crisp core draws on top of its own halo.
            Output.AddRange(Source);

            vh.Clear();
            vh.AddUIVertexTriangleStream(Output);
        }

        private static void AppendCopies(Vector2[] offsets, float alphaScale)
        {
            alphaScale = Mathf.Clamp01(alphaScale);
            foreach (Vector2 offset in offsets)
            {
                for (int i = 0; i < Source.Count; i++)
                {
                    UIVertex vertex = Source[i];
                    vertex.position.x += offset.x;
                    vertex.position.y += offset.y;
                    Color32 color = vertex.color;
                    // Halo strength follows the color's brightness, so dim
                    // colors glow less and black doesn't glow at all.
                    float brightness = Mathf.Max(color.r, Mathf.Max(color.g, color.b)) / 255f;
                    color.a = (byte)(color.a * alphaScale * brightness);
                    vertex.color = color;
                    Output.Add(vertex);
                }
            }
        }
    }
}

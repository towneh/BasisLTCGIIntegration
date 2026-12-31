using Basis.EventDriver;
using Unity.Scripting.LifecycleManagement;
using UnityEngine;

namespace Basis.Integration.LTCGI
{
    /// <summary>
    /// Feeds a <see cref="BasisMediaPlayer"/>'s picture into LTCGI's video texture so a
    /// dynamic LTCGI screen casts light that matches what the player shows.
    /// </summary>
    /// <remarks>
    /// The player hands out <see cref="BasisMediaPlayer.OutputTexture"/>, whose identity
    /// changes on load, resize and reconnect and whose row order depends on the platform.
    /// LTCGI samples one shared texture with mip levels standing in for blur, so this
    /// owns a mipmapped RenderTexture with a stable handle, copies each presented frame
    /// into it with the flips and projection of the screen's
    /// <see cref="BasisVideoMaterialOutput"/>, and binds it to LTCGI. Without LTCGI's blur
    /// chain (Fast Sampling, which LTCGI forces outside desktop builds) the texture is bound
    /// to the global LTCGI reads directly.
    /// </remarks>
    [AddComponentMenu("Basis/Basis LTCGI Video Adapter")]
    [DisallowMultipleComponent]
    [AutoStaticsCleanup]
    public sealed partial class BasisLTCGIVideoAdapter : MonoBehaviour
    {
        [Tooltip("Player to read frames from. If unassigned, GetComponentInParent<BasisMediaPlayer>() is used.")]
        public BasisMediaPlayer Player;

        [Tooltip("LTCGI runtime adapter to feed. If unassigned, the first one in the scene is used.")]
        public LTCGI_UdonAdapter Target;

        [Tooltip("The screen output the light matches: its flips, projection and placeholder. If unassigned, the first BasisVideoMaterialOutput under the player is used.")]
        public BasisVideoMaterialOutput Output;

        [Tooltip("Longest side of the texture handed to LTCGI, in pixels. Larger sources are scaled down. Area light and glossy reflections rarely need more.")]
        [Min(16)] public int MaxResolution = 1024;

        [Tooltip("Parts of the picture to hand to LTCGI, in the UVs the screen shows it with, in this order. One part of (0, 0, 1, 1) is the whole frame. With several, each fills one cell of the texture LTCGI reads (see Columns and PartUv), so the LTCGI screen for that part takes the cell's UVs.")]
        public Rect[] SourceRects = { new Rect(0f, 0f, 1f, 1f) };

        [Tooltip("Cells per row when there are several parts, filled left to right from the bottom row up. 0 puts every part in one row. LTCGI blurs its texture at a fixed 2:1, so a grid whose texture is near that shape blurs evenly both ways.")]
        [Min(0)] public int Columns;

        [Tooltip("Alternative Source Rects to switch between at runtime with the Layout property, for a screen whose mesh swaps between UV layouts. Each must have as many rectangles as Source Rects, because each part's cell stays where the LTCGI screens were baked.")]
        public SourceLayout[] Layouts;

        /// <summary>A named set of rectangles for <see cref="SourceRects"/>, used by <see cref="Layouts"/>.</summary>
        [System.Serializable]
        public struct SourceLayout
        {
            [Tooltip("A label for the inspector. The adapter doesn't use it.")]
            public string Name;

            [Tooltip("The rectangles Source Rects takes when this layout is chosen.")]
            public Rect[] Rects;
        }

        /// <summary>
        /// Index of the layout in use from <see cref="Layouts"/>, or -1 if none has been set. Setting it copies that
        /// layout's rectangles into <see cref="SourceRects"/>, and the light follows from the next frame. It's an int so
        /// that a uGUI Dropdown's On Value Changed can set it. An index outside <see cref="Layouts"/>, or a layout with a
        /// different number of rectangles, logs a warning and changes nothing.
        /// </summary>
        public int Layout
        {
            get => layout;
            set
            {
                if (Layouts == null || value < 0 || value >= Layouts.Length)
                {
                    BasisDebug.LogWarning($"BasisLTCGIVideoAdapter on '{name}': there's no layout {value}, as Layouts has {(Layouts != null ? Layouts.Length : 0)}. Layout not changed.", BasisDebug.LogTag.Video);
                    return;
                }
                Rect[] rects = Layouts[value].Rects;
                int parts = SourceRects != null ? SourceRects.Length : 0;
                if (rects == null || rects.Length != parts)
                {
                    BasisDebug.LogWarning($"BasisLTCGIVideoAdapter on '{name}': layout {value} has {(rects != null ? rects.Length : 0)} rectangles, but Source Rects has {parts}, the number the LTCGI screens were baked for. Layout not changed.", BasisDebug.LogTag.Video);
                    return;
                }
                layout = value;
                SourceRects = (Rect[])rects.Clone();
            }
        }

        private int layout = -1;

        private BasisMediaPlayer subscribed;
        private BasisVideoMaterialOutput output;
        // LTCGI has one live video input, so the first adapter enabled takes it and any other
        // disables itself.
        private static BasisLTCGIVideoAdapter active;
        private RenderTexture rt;
        // One part's column, copied into rt when there's more than one part.
        private RenderTexture partRT;
        private Texture source;
        private long blittedFrame = -1;
        private Rect[] blittedRects;
        private int blittedColumns;
        private Texture bound;
        private bool ended;

        private static readonly int IdMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int IdLod0 = Shader.PropertyToID("_Udon_LTCGI_Texture_LOD0");
        private static readonly int[] LodGlobalIds =
        {
            Shader.PropertyToID("_Udon_LTCGI_Texture_LOD1"),
            Shader.PropertyToID("_Udon_LTCGI_Texture_LOD2"),
            Shader.PropertyToID("_Udon_LTCGI_Texture_LOD3"),
        };

        private bool HasBlurChain => Target != null && Target.BlurCRTInput != null;

        private void Reset()
        {
            if (Player == null) Player = GetComponentInParent<BasisMediaPlayer>();
        }

        private void OnEnable()
        {
            if (active != null && active != this)
            {
                BasisDebug.LogWarning($"BasisLTCGIVideoAdapter on '{name}': '{active.name}' already feeds LTCGI's video input. Disable it first to light from this player.", BasisDebug.LogTag.Video);
                enabled = false;
                return;
            }
            if (Player == null) Player = GetComponentInParent<BasisMediaPlayer>();
            if (Player == null)
            {
                BasisDebug.LogWarning("BasisLTCGIVideoAdapter: no BasisMediaPlayer found; nothing to feed LTCGI.", BasisDebug.LogTag.Video);
                enabled = false;
                return;
            }
            if (Target == null) Target = FindAnyObjectByType<LTCGI_UdonAdapter>();
            if (Target == null)
            {
                BasisDebug.LogWarning("BasisLTCGIVideoAdapter: no LTCGI_UdonAdapter in the scene. Bake an LTCGI controller with at least one dynamic screen.", BasisDebug.LogTag.Video);
                enabled = false;
                return;
            }

            output = Output != null ? Output : Player.GetComponentInChildren<BasisVideoMaterialOutput>(true);
            if (output == null)
                BasisDebug.LogWarning($"BasisLTCGIVideoAdapter on '{name}': no BasisVideoMaterialOutput under the player. Using Mono projection, no flips and black when there's no picture.", BasisDebug.LogTag.Video);

            active = this;
            subscribed = Player;
            subscribed.OnOutputTextureChanged += HandleTextureChanged;
            subscribed.OnEnded += HandleEnded;
            BasisEventDriver.OnLateUpdate += SimulateLateUpdate;
            HandleTextureChanged(subscribed.OutputTexture);
        }

        private void OnDisable()
        {
            if (active == this) active = null;
            BasisEventDriver.OnLateUpdate -= SimulateLateUpdate;
            if (subscribed != null)
            {
                subscribed.OnOutputTextureChanged -= HandleTextureChanged;
                subscribed.OnEnded -= HandleEnded;
            }
            subscribed = null;
            output = null;
            source = null;
            blittedFrame = -1;
            ended = false;
            // Hand LTCGI back its own texture before releasing ours, so nothing samples a
            // destroyed RenderTexture.
            if (bound != null) Bind(ControllerVideoTexture);
            bound = null;
            ReleaseRT();
        }

        // The video texture the LTCGI controller was baked with, handed back when the adapter stops.
        private Texture ControllerVideoTexture =>
            Target != null && Target._LTCGI_LODs != null && Target._LTCGI_LODs.Length > 0 ? Target._LTCGI_LODs[0] : null;

        private void HandleTextureChanged(Texture texture)
        {
            source = texture;
            ended = false;
            if (texture == null)
            {
                ShowNoPicture();
                return;
            }
            EnsureRT(texture.width, texture.height);
            if (rt == null) return;
            Blit();
            Bind(rt);
        }

        // As the screen output does: a looping player starts again on the same texture, so the
        // last frame holds; otherwise the light goes to what the screen shows with no picture.
        private void HandleEnded()
        {
            if (subscribed == null || subscribed.Loop) return;
            ended = true;
            ShowNoPicture();
        }

        // The screen output's placeholder, or black where it has none, as the screen shows
        // before the first frame and after the end.
        private void ShowNoPicture()
        {
            Texture placeholder = output != null ? output.PlaceholderTexture : null;
            if (placeholder == null)
            {
                Bind(Texture2D.blackTexture);
                // A copy left marked keeps Basis treating the share as still on show.
                if (Basis.Scripts.Common.BasisProtectedTextures.IsProtected(rt)) ReleaseRT();
                return;
            }
            EnsureRT(placeholder.width, placeholder.height);
            if (rt == null) return;
            CopyParts(placeholder, Vector2.one, Vector2.zero);
            Bind(rt);
        }

        private void SimulateLateUpdate()
        {
            if (source != null && !ended && PartsChanged)
            {
                HandleTextureChanged(source);
                return;
            }
            if (ended && PartsChanged) ShowNoPicture();
            // Cover art and paused video present no new frames; there is nothing to copy. After
            // the end, only a frame presented once the player leaves Ended brings the video back,
            // at the video's size rather than the placeholder's. The poll that reports the end
            // can also count the last frames before it, so frames counted while still Ended are
            // taken as seen.
            if (ended && subscribed.State == BmState.Ended)
                blittedFrame = subscribed.PresentedFrameCount;
            else if (source != null && subscribed.PresentedFrameCount != blittedFrame)
            {
                if (ended) EnsureRT(source.width, source.height);
                if (rt != null)
                {
                    ended = false;
                    Blit();
                    if (bound != rt) Bind(rt);
                }
            }
            EnsureBound();
        }

        private void Bind(Texture texture)
        {
            if (Target == null) return;
            bound = texture;
            if (HasBlurChain)
                Target._SetVideoTexture(texture);
            else
                Shader.SetGlobalTexture(IdLod0, texture);
        }

        // LTCGI's start-up overwrites LOD0 with the baked video texture, and an external reset
        // (asset unload, render pipeline rebuild, a Desktop/VR switch) can clear the bindings
        // with nothing to put them back. Check them each frame and re-assert what was dropped.
        // Blur-chain shaders sample LOD0 directly too.
        private void EnsureBound()
        {
            if (Target == null || bound == null) return;
            bool blurChain = HasBlurChain;
            bool dropped = Shader.GetGlobalTexture(IdLod0) != bound
                || (blurChain && Target.BlurCRTInput.material != null && Target.BlurCRTInput.material.GetTexture(IdMainTex) != bound);
            var lods = Target._LTCGI_LODs;
            if (blurChain && lods != null)
                for (int j = 1; j < lods.Length && j - 1 < LodGlobalIds.Length; j++)
                    if (lods[j] != null && Shader.GetGlobalTexture(LodGlobalIds[j - 1]) != lods[j])
                    {
                        Shader.SetGlobalTexture(LodGlobalIds[j - 1], lods[j]);
                        dropped = true;
                    }
            if (dropped) Bind(bound);
        }

        private void Blit()
        {
            // LTCGI maps the light with the screen mesh's UVs, so use the screen output's flips
            // and projection.
            bool hasOutput = output != null;
            BasisVideoOutputMath.GetProjectionUv(
                hasOutput ? output.ProjectionMode : BasisVideoProjectionMode.Mono,
                hasOutput ? output.StereoEye : BasisVideoStereoEye.Left,
                out Vector2 scale, out Vector2 offset, out _);
            bool flipH = hasOutput && output.FlipHorizontally;
            // The frame's row order depends on the platform present path, so fold that
            // per-client correction into the authored flip, as BasisVideoMaterialOutput does.
            bool flipV = (hasOutput && output.FlipVertically) ^ subscribed.OutputFrameIsTopLeftOrigin;
            if (flipV && flipH) BasisVideoOutputMath.ApplyBothFlip(ref scale, ref offset);
            else if (flipV) BasisVideoOutputMath.ApplyVerticalFlip(ref scale, ref offset);
            else if (flipH) BasisVideoOutputMath.ApplyHorizontalFlip(ref scale, ref offset);
            CopyParts(source, scale, offset);
            blittedFrame = subscribed.PresentedFrameCount;
        }

        // The parts are in the UVs the screen shows, so each goes on after the projection and flips.
        private void CopyParts(Texture from, Vector2 scale, Vector2 offset)
        {
            Rect[] parts = Parts;
            // Blit leaves its destination active, where world scripts could read it; put back whatever was.
            RenderTexture previous = RenderTexture.active;
            if (parts.Length == 1)
            {
                Graphics.Blit(from, rt, Vector2.Scale(scale, parts[0].size), offset + Vector2.Scale(scale, parts[0].min));
            }
            else
            {
                int columns = GridColumns(parts.Length, Columns);
                // Cells with no part would otherwise blur stale or uninitialised texels into their neighbours.
                if (columns * GridRows(parts.Length, columns) > parts.Length)
                {
                    Graphics.SetRenderTarget(rt);
                    GL.Clear(false, true, Color.black);
                }
                // CopyTexture needs CopyTextureSupport.Basic. Every graphics API Basis builds for
                // (D3D11, D3D12, Vulkan) has it; a GLES-only target without it would need a shader path.
                for (int i = 0; i < parts.Length; i++)
                {
                    Graphics.Blit(from, partRT, Vector2.Scale(scale, parts[i].size), offset + Vector2.Scale(scale, parts[i].min));
                    Graphics.CopyTexture(partRT, 0, 0, 0, 0, partRT.width, partRT.height, rt, 0, 0,
                        i % columns * partRT.width, i / columns * partRT.height);
                }
                rt.GenerateMips();
            }
            RenderTexture.active = previous;
            Basis.Scripts.Common.BasisProtectedTextures.Follow(from, rt);
            blittedRects = SourceRects != null ? (Rect[])SourceRects.Clone() : null;
            blittedColumns = Columns;
        }

        /// <summary>
        /// The UVs of the cell part <paramref name="index"/> of <paramref name="count"/> fills in the texture LTCGI
        /// reads, with <paramref name="columns"/> cells per row (0 for one row): the UVs that part's LTCGI screen takes.
        /// </summary>
        public static Rect PartUv(int index, int count, int columns)
        {
            int c = GridColumns(count, columns), r = GridRows(count, c);
            return new Rect(index % c / (float)c, index / c / (float)r, 1f / c, 1f / r);
        }

        private static int GridColumns(int count, int columns) =>
            Mathf.Clamp(columns <= 0 ? count : columns, 1, Mathf.Max(1, count));

        private static int GridRows(int count, int columns) => Mathf.Max(1, (count + columns - 1) / columns);

        private bool PartsChanged
        {
            get
            {
                if (Columns != blittedColumns) return true;
                if (SourceRects == null || blittedRects == null) return SourceRects != blittedRects;
                if (SourceRects.Length != blittedRects.Length) return true;
                for (int i = 0; i < SourceRects.Length; i++)
                    if (SourceRects[i] != blittedRects[i]) return true;
                return false;
            }
        }

        // SourceRects clamped to the frame; an empty or degenerate part is the whole frame.
        private Rect[] Parts
        {
            get
            {
                if (SourceRects == null || SourceRects.Length == 0) return new[] { new Rect(0f, 0f, 1f, 1f) };
                var parts = new Rect[SourceRects.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    Rect s = SourceRects[i];
                    Rect r = Rect.MinMaxRect(Mathf.Clamp01(s.xMin), Mathf.Clamp01(s.yMin), Mathf.Clamp01(s.xMax), Mathf.Clamp01(s.yMax));
                    parts[i] = r.width > 0f && r.height > 0f ? r : new Rect(0f, 0f, 1f, 1f);
                }
                return parts;
            }
        }

        private void EnsureRT(int frameWidth, int frameHeight)
        {
            Rect[] parts = Parts;
            int partWidth = 0, partHeight = 0;
            foreach (Rect r in parts)
            {
                partWidth = Mathf.Max(partWidth, Mathf.RoundToInt(frameWidth * r.width));
                partHeight = Mathf.Max(partHeight, Mathf.RoundToInt(frameHeight * r.height));
            }
            if (partWidth <= 0 || partHeight <= 0) return;
            int columns = GridColumns(parts.Length, Columns), rows = GridRows(parts.Length, columns);
            float fit = Mathf.Min(1f, (float)MaxResolution / Mathf.Max(partWidth * columns, partHeight * rows));
            // Rounded down, so the cells together stay within MaxResolution.
            int pw = Mathf.Max(1, Mathf.FloorToInt(partWidth * fit + 1e-4f));
            int ph = Mathf.Max(1, Mathf.FloorToInt(partHeight * fit + 1e-4f));
            int w = pw * columns, h = ph * rows;
            bool packed = parts.Length > 1;
            if (rt != null && rt.width == w && rt.height == h && (partRT != null) == packed &&
                (!packed || (partRT.width == pw && partRT.height == ph))) return;
            ReleaseRT();
            // LTCGI samples this at mip levels in place of blur, so it needs a full chain. Packed parts are copied in
            // after rendering, so their mips are generated once all are in.
            rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "BasisLTCGIVideo",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                useMipMap = true,
                autoGenerateMips = !packed,
            };
            rt.Create();
            if (packed)
            {
                partRT = new RenderTexture(pw, ph, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "BasisLTCGIVideoPart",
                    wrapMode = TextureWrapMode.Clamp,
                };
                partRT.Create();
            }
        }

        private void ReleaseRT()
        {
            if (partRT != null)
            {
                partRT.Release();
                if (Application.isPlaying) Destroy(partRT); else DestroyImmediate(partRT);
                partRT = null;
            }
            if (rt == null) return;
            Basis.Scripts.Common.BasisProtectedTextures.Release(rt);
            rt.Release();
            if (Application.isPlaying) Destroy(rt); else DestroyImmediate(rt);
            rt = null;
        }
    }
}

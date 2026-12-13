using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Exports the currently assembled Alice Gear Aegis actress (Body, Face, Hair, Top/Bottom Gear,
    /// Weapons, Accessories) to industry-standard 3D formats:
    ///   1. Binary glTF 2.0 (.glb) — single self-contained file with FULL skeleton armature, skin weights,
    ///      inverseBindMatrices, current bone pose, static weapon/gear attachments, and embedded PNG textures
    ///      (ready to open directly in Blender, Unity, Godot, Unreal, or Windows 3D Viewer).
    ///   2. Wavefront OBJ (.obj + .mtl + .png textures) — baked in the exact current pose & facial expression.
    /// Reads non-readable (isReadable == false) AssetBundle meshes safely via AsyncGPUReadback on GPU
    /// GraphicsBuffers and extracts compressed textures via GPU RenderTexture blit.
    /// </summary>
    public static class ActressModelExporter
    {
        private sealed class ExtractedMeshData
        {
            public Vector3[] Positions;
            public Vector3[] Normals;
            public Vector2[] UVs;
            public BoneWeight[] BoneWeights;
            public int[][] SubMeshIndices;
            public bool HasSkinWeights;
        }

        private sealed class RenderExportItem
        {
            public Renderer Renderer;
            public SkinnedMeshRenderer Skinned;
            public Mesh SharedMesh;
            public Material[] Materials;
            public ExtractedMeshData MeshData;
            public Transform[] Bones;
            public Matrix4x4[] Bindposes;
        }

        public static IEnumerator ExportActressGlbAsync(
            GameObject characterRoot,
            string outputPath,
            Action<string> onStatus,
            Action<bool, string> onComplete)
        {
            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "No actress loaded to export.");
                yield break;
            }

            onStatus?.Invoke("Reading actress meshes from GPU for .glb export...");
            var items = new List<RenderExportItem>();
            yield return CollectRenderItemsAsync(characterRoot, includeSkinWeights: true, items, onStatus);

            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "Export cancelled: the actress was unloaded during export.");
                yield break;
            }

            if (items.Count == 0)
            {
                onComplete?.Invoke(false, "No visible meshes found on the active actress.");
                yield break;
            }

            onStatus?.Invoke($"Writing rigged .glb ({items.Count} meshes + skeleton + PNG textures)...");
            yield return null;

            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "Export cancelled: the actress was unloaded during export.");
                yield break;
            }

            string err = null;
            try
            {
                string dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                WriteGlbFile(characterRoot, items, outputPath);
            }
            catch (Exception ex)
            {
                err = ex.Message;
                Debug.LogError($"[AgaViewer] GLB export failed: {ex}");
            }

            if (err != null)
                onComplete?.Invoke(false, $"GLB export failed: {err}");
            else
                onComplete?.Invoke(true, outputPath);
        }

        public static IEnumerator ExportActressObjAsync(
            GameObject characterRoot,
            string outputObjPath,
            Action<string> onStatus,
            Action<bool, string> onComplete)
        {
            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "No actress loaded to export.");
                yield break;
            }

            onStatus?.Invoke("Reading actress meshes from GPU for .obj export...");
            var items = new List<RenderExportItem>();
            yield return CollectRenderItemsAsync(characterRoot, includeSkinWeights: true, items, onStatus);

            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "Export cancelled: the actress was unloaded during export.");
                yield break;
            }

            if (items.Count == 0)
            {
                onComplete?.Invoke(false, "No visible meshes found on the active actress.");
                yield break;
            }

            onStatus?.Invoke($"Writing posed .obj + .mtl + PNG textures ({items.Count} meshes)...");
            yield return null;

            if (characterRoot == null)
            {
                onComplete?.Invoke(false, "Export cancelled: the actress was unloaded during export.");
                yield break;
            }

            string err = null;
            try
            {
                string dir = Path.GetDirectoryName(outputObjPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                WriteObjFile(characterRoot, items, outputObjPath);
            }
            catch (Exception ex)
            {
                err = ex.Message;
                Debug.LogError($"[AgaViewer] OBJ export failed: {ex}");
            }

            if (err != null)
                onComplete?.Invoke(false, $"OBJ export failed: {err}");
            else
                onComplete?.Invoke(true, outputObjPath);
        }

        private static IEnumerator CollectRenderItemsAsync(
            GameObject root,
            bool includeSkinWeights,
            List<RenderExportItem> results,
            Action<string> onStatus)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(includeInactive: false);
            int idx = 0;
            foreach (var rend in renderers)
            {
                if (rend == null || !rend.enabled || !rend.gameObject.activeInHierarchy)
                    continue;
                if (rend is ParticleSystemRenderer || rend is TrailRenderer || rend is LineRenderer)
                    continue;

                var smr = rend as SkinnedMeshRenderer;
                Mesh mesh = null;
                if (smr != null)
                {
                    mesh = smr.sharedMesh;
                }
                else
                {
                    var mf = rend.GetComponent<MeshFilter>();
                    if (mf != null) mesh = mf.sharedMesh;
                }

                if (mesh == null || mesh.vertexCount == 0 || mesh.subMeshCount == 0)
                    continue;

                ExtractedMeshData extracted = null;
                yield return ExtractMeshFromGpuAsync(mesh, smr, includeSkinWeights, d => extracted = d);

                // The actress may have been unloaded or swapped while we waited on the GPU.
                if (root == null)
                    yield break;
                if (rend == null || mesh == null)
                    continue;

                if (extracted == null || extracted.Positions == null || extracted.Positions.Length == 0)
                    continue;

                Matrix4x4[] bindposes = null;
                Transform[] bones = null;
                if (smr != null && smr.bones != null && smr.bones.Length > 0)
                {
                    bones = smr.bones;
                    try { bindposes = mesh.bindposes; } catch { bindposes = null; }
                }

                results.Add(new RenderExportItem
                {
                    Renderer = rend,
                    Skinned = smr,
                    SharedMesh = mesh,
                    Materials = rend.sharedMaterials ?? Array.Empty<Material>(),
                    MeshData = extracted,
                    Bones = bones,
                    Bindposes = bindposes
                });

                idx++;
                if ((idx & 3) == 0)
                    onStatus?.Invoke($"Reading actress meshes ({idx}/{renderers.Length})...");
            }
        }

        private static IEnumerator ExtractMeshFromGpuAsync(
            Mesh mesh,
            SkinnedMeshRenderer smr,
            bool wantSkinWeights,
            Action<ExtractedMeshData> onDone)
        {
            int vertCount = mesh.vertexCount;
            var attrs = mesh.GetVertexAttributes();

            // Determine which vertex streams we need
            var streamIds = new HashSet<int>();
            int posStream = -1, posOff = 0, posDim = 0; VertexAttributeFormat posFmt = VertexAttributeFormat.Float32;
            int nrmStream = -1, nrmOff = 0, nrmDim = 0; VertexAttributeFormat nrmFmt = VertexAttributeFormat.Float32;
            int uvStream = -1, uvOff = 0, uvDim = 0; VertexAttributeFormat uvFmt = VertexAttributeFormat.Float32;
            int bwStream = -1, bwOff = 0, bwDim = 0; VertexAttributeFormat bwFmt = VertexAttributeFormat.Float32;
            int biStream = -1, biOff = 0, biDim = 0; VertexAttributeFormat biFmt = VertexAttributeFormat.UInt32;

            for (int i = 0; i < attrs.Length; i++)
            {
                var a = attrs[i];
                int off = mesh.GetVertexAttributeOffset(a.attribute);
                switch (a.attribute)
                {
                    case VertexAttribute.Position:
                        posStream = a.stream; posOff = off; posFmt = a.format; posDim = a.dimension;
                        streamIds.Add(a.stream);
                        break;
                    case VertexAttribute.Normal:
                        nrmStream = a.stream; nrmOff = off; nrmFmt = a.format; nrmDim = a.dimension;
                        streamIds.Add(a.stream);
                        break;
                    case VertexAttribute.TexCoord0:
                        uvStream = a.stream; uvOff = off; uvFmt = a.format; uvDim = a.dimension;
                        streamIds.Add(a.stream);
                        break;
                    case VertexAttribute.BlendWeight:
                        if (wantSkinWeights)
                        {
                            bwStream = a.stream; bwOff = off; bwFmt = a.format; bwDim = a.dimension;
                            streamIds.Add(a.stream);
                        }
                        break;
                    case VertexAttribute.BlendIndices:
                        if (wantSkinWeights)
                        {
                            biStream = a.stream; biOff = off; biFmt = a.format; biDim = a.dimension;
                            streamIds.Add(a.stream);
                        }
                        break;
                }
            }

            if (posStream < 0)
            {
                onDone?.Invoke(null);
                yield break;
            }

            // Read vertex stream bytes from GPU via AsyncGPUReadback (works even when mesh.isReadable == false!)
            var streamBytes = new Dictionary<int, byte[]>();
            var streamStrides = new Dictionary<int, int>();
            bool gpuFailed = false;

            foreach (int sid in streamIds)
            {
                streamStrides[sid] = mesh.GetVertexBufferStride(sid);
                GraphicsBuffer vb = null;
                try
                {
                    vb = mesh.GetVertexBuffer(sid);
                }
                catch
                {
                    gpuFailed = true;
                }

                if (vb == null || gpuFailed)
                {
                    vb?.Dispose();
                    gpuFailed = true;
                    break;
                }

                var req = AsyncGPUReadback.Request(vb);
                while (!req.done)
                    yield return null;

                if (req.hasError)
                {
                    gpuFailed = true;
                    vb.Dispose();
                    break;
                }

                streamBytes[sid] = req.GetData<byte>().ToArray();
                vb.Dispose();
            }

            // Read index buffer from GPU
            byte[] idxBytes = null;
            if (!gpuFailed)
            {
                GraphicsBuffer ib = null;
                try { ib = mesh.GetIndexBuffer(); } catch { gpuFailed = true; }
                if (ib == null || gpuFailed)
                {
                    ib?.Dispose();
                    gpuFailed = true;
                }
                else
                {
                    var req = AsyncGPUReadback.Request(ib);
                    while (!req.done)
                        yield return null;
                    if (req.hasError)
                        gpuFailed = true;
                    else
                        idxBytes = req.GetData<byte>().ToArray();
                    ib.Dispose();
                }
            }

            // Mesh or renderer destroyed while waiting on GPU readback: report nothing instead of throwing later.
            if (mesh == null || (!ReferenceEquals(smr, null) && smr == null))
            {
                onDone?.Invoke(null);
                yield break;
            }

            if (gpuFailed || idxBytes == null)
            {
                // Fallback for readable meshes or SkinnedMeshRenderer.BakeMesh
                onDone?.Invoke(TryExtractFallback(mesh, smr));
                yield break;
            }

            var positions = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            BoneWeight[] weights = (bwStream >= 0 && biStream >= 0) ? new BoneWeight[vertCount] : null;

            byte[] posBuf = streamBytes[posStream];
            int posStride = streamStrides[posStream];
            byte[] nrmBuf = nrmStream >= 0 ? streamBytes[nrmStream] : null;
            int nrmStride = nrmStream >= 0 ? streamStrides[nrmStream] : 0;
            byte[] uvBuf = uvStream >= 0 ? streamBytes[uvStream] : null;
            int uvStride = uvStream >= 0 ? streamStrides[uvStream] : 0;
            byte[] bwBuf = bwStream >= 0 ? streamBytes[bwStream] : null;
            int bwStride = bwStream >= 0 ? streamStrides[bwStream] : 0;
            byte[] biBuf = biStream >= 0 ? streamBytes[biStream] : null;
            int biStride = biStream >= 0 ? streamStrides[biStream] : 0;

            for (int v = 0; v < vertCount; v++)
            {
                int po = v * posStride + posOff;
                positions[v] = ReadVec3(posBuf, po, posFmt, posDim);

                if (nrmBuf != null)
                {
                    int no = v * nrmStride + nrmOff;
                    Vector3 n = ReadVec3(nrmBuf, no, nrmFmt, nrmDim);
                    normals[v] = n.sqrMagnitude > 1e-6f ? n.normalized : Vector3.up;
                }
                else
                {
                    normals[v] = Vector3.up;
                }

                if (uvBuf != null)
                {
                    int uo = v * uvStride + uvOff;
                    uvs[v] = ReadVec2(uvBuf, uo, uvFmt, uvDim);
                }

                if (weights != null)
                {
                    int bwo = v * bwStride + bwOff;
                    int bio = v * biStride + biOff;
                    Vector4 w = ReadVec4Float(bwBuf, bwo, bwFmt, bwDim);
                    int b0, b1, b2, b3;
                    ReadVec4Int(biBuf, bio, biFmt, biDim, out b0, out b1, out b2, out b3);
                    float sum = w.x + w.y + w.z + w.w;
                    if (sum > 1e-5f) w /= sum;
                    else { w = new Vector4(1f, 0f, 0f, 0f); }
                    weights[v] = new BoneWeight
                    {
                        boneIndex0 = b0, boneIndex1 = b1, boneIndex2 = b2, boneIndex3 = b3,
                        weight0 = w.x, weight1 = w.y, weight2 = w.z, weight3 = w.w
                    };
                }
            }

            // Decode submesh triangle indices
            bool idx32 = mesh.indexFormat == IndexFormat.UInt32;
            int idxElemSize = idx32 ? 4 : 2;
            int subCount = mesh.subMeshCount;
            var subIndices = new int[subCount][];
            for (int s = 0; s < subCount; s++)
            {
                var desc = mesh.GetSubMesh(s);
                int count = desc.indexCount;
                var arr = new int[count];
                int baseV = desc.baseVertex;
                for (int k = 0; k < count; k++)
                {
                    int byteOff = (desc.indexStart + k) * idxElemSize;
                    if (byteOff + idxElemSize > idxBytes.Length) break;
                    int rawIdx = idx32
                        ? (int)BitConverter.ToUInt32(idxBytes, byteOff)
                        : BitConverter.ToUInt16(idxBytes, byteOff);
                    arr[k] = Mathf.Clamp(rawIdx + baseV, 0, vertCount - 1);
                }
                subIndices[s] = arr;
            }

            // If this is a BlendShape-driven face mesh (0 bones, active blendshapes), apply active blendshape deltas via BakeMesh
            if (smr != null && mesh.blendShapeCount > 0 && (smr.bones == null || smr.bones.Length == 0))
            {
                bool anyWeight = false;
                for (int b = 0; b < mesh.blendShapeCount; b++)
                {
                    if (smr.GetBlendShapeWeight(b) > 0.01f) { anyWeight = true; break; }
                }
                if (anyWeight)
                {
                    var baked = new Mesh();
                    try
                    {
                        smr.BakeMesh(baked, false);
                        if (baked.isReadable && baked.vertexCount == vertCount)
                        {
                            var bp = baked.vertices;
                            var bn = baked.normals;
                            if (bp != null && bp.Length == vertCount) positions = bp;
                            if (bn != null && bn.Length == vertCount) normals = bn;
                        }
                    }
                    catch { }
                    finally { UnityEngine.Object.Destroy(baked); }
                }
            }
            else if (smr != null && mesh.blendShapeCount > 0)
            {
                // Boned mesh with active blendshapes: add deltas to bind-pose data so skinning still applies on top.
                ApplyBlendShapeDeltas(mesh, smr, positions, normals);
            }

            onDone?.Invoke(new ExtractedMeshData
            {
                Positions = positions,
                Normals = normals,
                UVs = uvs,
                BoneWeights = weights,
                SubMeshIndices = subIndices,
                HasSkinWeights = weights != null
            });
        }

        // Adds the renderer's active blendshape deltas to bind-pose positions/normals (in place, all-or-nothing).
        private static void ApplyBlendShapeDeltas(Mesh mesh, SkinnedMeshRenderer smr, Vector3[] positions, Vector3[] normals)
        {
            int vCount = positions.Length;
            if (mesh.vertexCount != vCount || normals == null || normals.Length != vCount) return;

            Vector3[] outPos = null, outNrm = null;
            Vector3[] dA = null, nA = null, dB = null, nB = null;
            try
            {
                for (int s = 0; s < mesh.blendShapeCount; s++)
                {
                    float w = smr.GetBlendShapeWeight(s);
                    if (Mathf.Abs(w) <= 0.01f) continue;
                    int frames = mesh.GetBlendShapeFrameCount(s);
                    if (frames <= 0) continue;

                    if (outPos == null)
                    {
                        outPos = (Vector3[])positions.Clone();
                        outNrm = (Vector3[])normals.Clone();
                        dA = new Vector3[vCount]; nA = new Vector3[vCount];
                        dB = new Vector3[vCount]; nB = new Vector3[vCount];
                    }

                    int fa, fb;
                    float ka, kb;
                    float w0 = mesh.GetBlendShapeFrameWeight(s, 0);
                    if (frames == 1 || w <= w0)
                    {
                        fa = 0; fb = -1;
                        ka = Mathf.Abs(w0) > 1e-6f ? w / w0 : 0f;
                        kb = 0f;
                    }
                    else
                    {
                        int k = 0;
                        while (k < frames - 2 && w > mesh.GetBlendShapeFrameWeight(s, k + 1)) k++;
                        float wk = mesh.GetBlendShapeFrameWeight(s, k);
                        float wk1 = mesh.GetBlendShapeFrameWeight(s, k + 1);
                        float t = Mathf.Abs(wk1 - wk) > 1e-6f ? (w - wk) / (wk1 - wk) : 1f;
                        fa = k; fb = k + 1;
                        ka = 1f - t; kb = t;
                    }

                    mesh.GetBlendShapeFrameVertices(s, fa, dA, nA, null);
                    if (fb >= 0) mesh.GetBlendShapeFrameVertices(s, fb, dB, nB, null);

                    for (int v = 0; v < vCount; v++)
                    {
                        Vector3 dp = dA[v] * ka;
                        Vector3 dn = nA[v] * ka;
                        if (fb >= 0) { dp += dB[v] * kb; dn += nB[v] * kb; }
                        outPos[v] += dp;
                        outNrm[v] += dn;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Blendshape bake skipped for '{mesh.name}': {ex.Message}");
                return;
            }

            if (outPos == null) return;
            for (int v = 0; v < vCount; v++)
            {
                positions[v] = outPos[v];
                Vector3 n = outNrm[v];
                normals[v] = n.sqrMagnitude > 1e-6f ? n.normalized : Vector3.up;
            }
        }

        private static ExtractedMeshData TryExtractFallback(Mesh mesh, SkinnedMeshRenderer smr)
        {
            Mesh src = mesh;
            Mesh tempBaked = null;
            if (!mesh.isReadable && smr != null)
            {
                tempBaked = new Mesh();
                try { smr.BakeMesh(tempBaked, false); src = tempBaked; } catch { }
            }
            if (src == null || !src.isReadable)
            {
                if (tempBaked != null) UnityEngine.Object.Destroy(tempBaked);
                return null;
            }

            try
            {
                var subIndices = new int[src.subMeshCount][];
                for (int s = 0; s < src.subMeshCount; s++)
                    subIndices[s] = src.GetTriangles(s);
                return new ExtractedMeshData
                {
                    Positions = src.vertices,
                    Normals = src.normals != null && src.normals.Length == src.vertexCount ? src.normals : new Vector3[src.vertexCount],
                    UVs = src.uv != null && src.uv.Length == src.vertexCount ? src.uv : new Vector2[src.vertexCount],
                    BoneWeights = null,
                    SubMeshIndices = subIndices,
                    HasSkinWeights = false
                };
            }
            finally
            {
                if (tempBaked != null) UnityEngine.Object.Destroy(tempBaked);
            }
        }

        // ==================== Binary Attribute Decoders ====================

        private static float ReadScalarFloat(byte[] buf, int off, VertexAttributeFormat fmt)
        {
            if (off < 0) return 0f;
            switch (fmt)
            {
                case VertexAttributeFormat.Float32:
                    return off + 4 <= buf.Length ? BitConverter.ToSingle(buf, off) : 0f;
                case VertexAttributeFormat.Float16:
                    return off + 2 <= buf.Length ? Mathf.HalfToFloat(BitConverter.ToUInt16(buf, off)) : 0f;
                case VertexAttributeFormat.UNorm8:
                    return off + 1 <= buf.Length ? buf[off] / 255f : 0f;
                case VertexAttributeFormat.SNorm8:
                    return off + 1 <= buf.Length ? Mathf.Max(-1f, (sbyte)buf[off] / 127f) : 0f;
                case VertexAttributeFormat.UNorm16:
                    return off + 2 <= buf.Length ? BitConverter.ToUInt16(buf, off) / 65535f : 0f;
                case VertexAttributeFormat.SNorm16:
                    return off + 2 <= buf.Length ? Mathf.Max(-1f, BitConverter.ToInt16(buf, off) / 32767f) : 0f;
                default:
                    return 0f;
            }
        }

        private static int FormatSize(VertexAttributeFormat fmt)
        {
            switch (fmt)
            {
                case VertexAttributeFormat.Float32:
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    return 4;
                case VertexAttributeFormat.Float16:
                case VertexAttributeFormat.UNorm16:
                case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    return 2;
                default:
                    return 1;
            }
        }

        private static Vector2 ReadVec2(byte[] buf, int off, VertexAttributeFormat fmt, int dim)
        {
            int sz = FormatSize(fmt);
            float x = dim >= 1 ? ReadScalarFloat(buf, off, fmt) : 0f;
            float y = dim >= 2 ? ReadScalarFloat(buf, off + sz, fmt) : 0f;
            return new Vector2(x, y);
        }

        private static Vector3 ReadVec3(byte[] buf, int off, VertexAttributeFormat fmt, int dim)
        {
            int sz = FormatSize(fmt);
            float x = dim >= 1 ? ReadScalarFloat(buf, off, fmt) : 0f;
            float y = dim >= 2 ? ReadScalarFloat(buf, off + sz, fmt) : 0f;
            float z = dim >= 3 ? ReadScalarFloat(buf, off + sz * 2, fmt) : 0f;
            return new Vector3(x, y, z);
        }

        private static Vector4 ReadVec4Float(byte[] buf, int off, VertexAttributeFormat fmt, int dim)
        {
            int sz = FormatSize(fmt);
            float x = dim >= 1 ? ReadScalarFloat(buf, off, fmt) : 0f;
            float y = dim >= 2 ? ReadScalarFloat(buf, off + sz, fmt) : 0f;
            float z = dim >= 3 ? ReadScalarFloat(buf, off + sz * 2, fmt) : 0f;
            float w = dim >= 4 ? ReadScalarFloat(buf, off + sz * 3, fmt) : 0f;
            return new Vector4(x, y, z, w);
        }

        private static int ReadScalarInt(byte[] buf, int off, VertexAttributeFormat fmt)
        {
            if (off < 0) return 0;
            switch (fmt)
            {
                case VertexAttributeFormat.UInt32: return off + 4 <= buf.Length ? (int)BitConverter.ToUInt32(buf, off) : 0;
                case VertexAttributeFormat.SInt32: return off + 4 <= buf.Length ? BitConverter.ToInt32(buf, off) : 0;
                case VertexAttributeFormat.UInt16: return off + 2 <= buf.Length ? BitConverter.ToUInt16(buf, off) : 0;
                case VertexAttributeFormat.SInt16: return off + 2 <= buf.Length ? BitConverter.ToInt16(buf, off) : 0;
                case VertexAttributeFormat.UInt8:  return off + 1 <= buf.Length ? buf[off] : 0;
                case VertexAttributeFormat.SInt8:  return off + 1 <= buf.Length ? (sbyte)buf[off] : 0;
                default: return 0;
            }
        }

        private static void ReadVec4Int(byte[] buf, int off, VertexAttributeFormat fmt, int dim, out int b0, out int b1, out int b2, out int b3)
        {
            int sz = FormatSize(fmt);
            b0 = dim >= 1 ? ReadScalarInt(buf, off, fmt) : 0;
            b1 = dim >= 2 ? ReadScalarInt(buf, off + sz, fmt) : 0;
            b2 = dim >= 3 ? ReadScalarInt(buf, off + sz * 2, fmt) : 0;
            b3 = dim >= 4 ? ReadScalarInt(buf, off + sz * 3, fmt) : 0;
        }

        // ==================== Texture GPU PNG Extraction ====================

        private static byte[] ExtractTextureToPng(Texture tex)
        {
            if (tex == null || tex.width <= 0 || tex.height <= 0)
                return null;

            int w = Mathf.Min(tex.width, 4096);
            int h = Mathf.Min(tex.height, 4096);
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture prev = RenderTexture.active;
            Texture2D readable = null;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                readable = new Texture2D(w, h, TextureFormat.RGBA32, false);
                readable.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                readable.Apply(false, false);
                return readable.EncodeToPNG();
            }
            catch
            {
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                if (readable != null) UnityEngine.Object.Destroy(readable);
            }
        }

        private static Texture GetMainTexture(Material mat)
        {
            if (mat == null) return null;
            if (mat.HasProperty("_MainTex"))
            {
                var t = mat.GetTexture("_MainTex");
                if (t != null) return t;
            }
            if (mat.HasProperty("_BaseMap"))
            {
                var t = mat.GetTexture("_BaseMap");
                if (t != null) return t;
            }
            return mat.mainTexture;
        }

        // ==================== Binary glTF 2.0 (.glb) Writer ====================

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatIntUnion
        {
            [FieldOffset(0)] public float Float;
            [FieldOffset(0)] public uint Bits;
        }

        private static void WriteFloatLE(byte[] dst, int offset, float v)
        {
            uint bits = new FloatIntUnion { Float = v }.Bits;
            dst[offset] = (byte)bits;
            dst[offset + 1] = (byte)(bits >> 8);
            dst[offset + 2] = (byte)(bits >> 16);
            dst[offset + 3] = (byte)(bits >> 24);
        }

        private static void WriteUInt32LE(byte[] dst, int offset, uint v)
        {
            dst[offset] = (byte)v;
            dst[offset + 1] = (byte)(v >> 8);
            dst[offset + 2] = (byte)(v >> 16);
            dst[offset + 3] = (byte)(v >> 24);
        }

        private static void WriteUInt16LE(byte[] dst, int offset, ushort v)
        {
            dst[offset] = (byte)v;
            dst[offset + 1] = (byte)(v >> 8);
        }

        private static ulong HashBytesFnv1a(byte[] data)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
                h = (h ^ data[i]) * 1099511628211UL;
            return h;
        }

        private static void WriteGlbFile(GameObject root, List<RenderExportItem> items, string outputPath)
        {
            var bin = new MemoryStream(4 * 1024 * 1024);
            var bw = new BinaryWriter(bin);

            var bufferViews = new List<string>();
            var accessors = new List<string>();
            var images = new List<string>();
            var textures = new List<string>();
            var materials = new List<string>();
            var meshes = new List<string>();
            var skins = new List<string>();

            // Helper: align binary stream to 4-byte boundary and add a bufferView
            int AddBufferView(byte[] data, int target)
            {
                while ((bin.Position & 3) != 0) bw.Write((byte)0);
                int byteOffset = (int)bin.Position;
                bw.Write(data);
                int byteLength = data.Length;
                while ((bin.Position & 3) != 0) bw.Write((byte)0);

                string targetPart = target > 0 ? $",\"target\":{target}" : string.Empty;
                bufferViews.Add($"{{\"buffer\":0,\"byteOffset\":{byteOffset},\"byteLength\":{byteLength}{targetPart}}}");
                return bufferViews.Count - 1;
            }

            int AddAccessor(int bv, int compType, int count, string type, float[] min = null, float[] max = null)
            {
                var sb = new StringBuilder();
                sb.Append($"{{\"bufferView\":{bv},\"componentType\":{compType},\"count\":{count},\"type\":\"{type}\"");
                if (min != null && max != null)
                {
                    sb.Append(",\"min\":[");
                    for (int i = 0; i < min.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(FmtExact(min[i]));
                    }
                    sb.Append("],\"max\":[");
                    for (int i = 0; i < max.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(FmtExact(max[i]));
                    }
                    sb.Append(']');
                }
                sb.Append('}');
                accessors.Add(sb.ToString());
                return accessors.Count - 1;
            }

            // 1. Collect full Transform hierarchy under CharacterRoot as glTF nodes
            var allTransforms = new List<Transform>();
            var trToNodeIdx = new Dictionary<Transform, int>();
            void Traverse(Transform tr)
            {
                if (tr == null) return;
                if (!trToNodeIdx.ContainsKey(tr))
                {
                    trToNodeIdx[tr] = allTransforms.Count;
                    allTransforms.Add(tr);
                }
                for (int c = 0; c < tr.childCount; c++)
                    Traverse(tr.GetChild(c));
            }
            Traverse(root.transform);

            // Ensure any bones referenced by SkinnedMeshRenderers are registered
            foreach (var it in items)
            {
                if (it.Bones == null) continue;
                foreach (var b in it.Bones)
                {
                    if (b != null && !trToNodeIdx.ContainsKey(b))
                    {
                        trToNodeIdx[b] = allTransforms.Count;
                        allTransforms.Add(b);
                    }
                }
            }

            // Deduplicate textures & materials
            var texIdToGltfTex = new Dictionary<int, int>();
            var pngHashToGltfTex = new Dictionary<(ulong hash, int len), int>();
            var matIdToGltfMat = new Dictionary<int, int>();

            int GetOrCreateMaterial(Material mat)
            {
                if (mat == null)
                {
                    if (matIdToGltfMat.TryGetValue(0, out int defIdx)) return defIdx;
                    materials.Add("{\"name\":\"Default\",\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1,1],\"metallicFactor\":0,\"roughnessFactor\":0.9},\"doubleSided\":true}");
                    matIdToGltfMat[0] = materials.Count - 1;
                    return materials.Count - 1;
                }

                int mid = mat.GetInstanceID();
                if (matIdToGltfMat.TryGetValue(mid, out int existing))
                    return existing;

                int texIdx = -1;
                Texture mainTex = GetMainTexture(mat);
                if (mainTex != null)
                {
                    int tid = mainTex.GetInstanceID();
                    if (!texIdToGltfTex.TryGetValue(tid, out texIdx))
                    {
                        byte[] png = ExtractTextureToPng(mainTex);
                        if (png != null && png.Length > 0)
                        {
                            // Content-hash deduplication: never embed duplicate PNG blobs inside the .glb!
                            var hashKey = (HashBytesFnv1a(png), png.Length);
                            if (!pngHashToGltfTex.TryGetValue(hashKey, out texIdx))
                            {
                                int bv = AddBufferView(png, 0);
                                images.Add($"{{\"bufferView\":{bv},\"mimeType\":\"image/png\"}}");
                                int imgIdx = images.Count - 1;
                                textures.Add($"{{\"sampler\":0,\"source\":{imgIdx}}}");
                                texIdx = textures.Count - 1;
                                pngHashToGltfTex[hashKey] = texIdx;
                            }
                            texIdToGltfTex[tid] = texIdx;
                        }
                    }
                }

                string shName = mat.shader != null ? mat.shader.name.ToLowerInvariant() : string.Empty;
                string mName = (mat.name ?? "Mat").ToLowerInvariant();
                bool isBlend = shName.Contains("alpha") || shName.Contains("transparent") || shName.Contains("glass") || shName.Contains("eyebrow") || mName.Contains("glass");
                string alphaPart = isBlend ? ",\"alphaMode\":\"BLEND\"" : string.Empty;

                var msb = new StringBuilder();
                msb.Append($"{{\"name\":{JsonStr(mat.name ?? "Material")},\"pbrMetallicRoughness\":{{");
                if (texIdx >= 0)
                    msb.Append($"\"baseColorTexture\":{{\"index\":{texIdx}}},");
                msb.Append($"\"baseColorFactor\":[1,1,1,1],\"metallicFactor\":0,\"roughnessFactor\":0.9}}{alphaPart},\"doubleSided\":true}}");
                materials.Add(msb.ToString());
                int newIdx = materials.Count - 1;
                matIdToGltfMat[mid] = newIdx;
                return newIdx;
            }

            // Track mesh & skin assignments per node (create dedicated child nodes for each renderer so hierarchy stays clean)
            var nodeMeshIdx = new Dictionary<int, int>();
            var nodeSkinIdx = new Dictionary<int, int>();
            var extraChildNodes = new List<(int parentIdx, string name, int meshIdx, int skinIdx)>();

            // 2. Build glTF meshes & skins
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var md = item.MeshData;
                int vCount = md.Positions.Length;

                bool useSkin = item.Skinned != null && md.HasSkinWeights && item.Bones != null && item.Bones.Length > 0 &&
                               item.Bindposes != null && item.Bindposes.Length == item.Bones.Length;

                // Positions (Unity -> glTF: negate X)
                byte[] posBytes = new byte[vCount * 12];
                Vector3 minP = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 maxP = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int v = 0; v < vCount; v++)
                {
                    Vector3 p = md.Positions[v];
                    float gx = -p.x, gy = p.y, gz = p.z;
                    if (gx < minP.x) minP.x = gx; if (gy < minP.y) minP.y = gy; if (gz < minP.z) minP.z = gz;
                    if (gx > maxP.x) maxP.x = gx; if (gy > maxP.y) maxP.y = gy; if (gz > maxP.z) maxP.z = gz;
                    int po = v * 12;
                    WriteFloatLE(posBytes, po, gx);
                    WriteFloatLE(posBytes, po + 4, gy);
                    WriteFloatLE(posBytes, po + 8, gz);
                }
                int posBv = AddBufferView(posBytes, 34962);
                int posAcc = AddAccessor(posBv, 5126, vCount, "VEC3",
                    new[] { minP.x, minP.y, minP.z }, new[] { maxP.x, maxP.y, maxP.z });

                // Normals (Unity -> glTF: negate X)
                byte[] nrmBytes = new byte[vCount * 12];
                for (int v = 0; v < vCount; v++)
                {
                    Vector3 n = md.Normals[v];
                    float nx = -n.x, ny = n.y, nz = n.z;
                    float len = Mathf.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len > 1e-5f) { nx /= len; ny /= len; nz /= len; }
                    else { nx = 0f; ny = 1f; nz = 0f; }
                    int no = v * 12;
                    WriteFloatLE(nrmBytes, no, nx);
                    WriteFloatLE(nrmBytes, no + 4, ny);
                    WriteFloatLE(nrmBytes, no + 8, nz);
                }
                int nrmBv = AddBufferView(nrmBytes, 34962);
                int nrmAcc = AddAccessor(nrmBv, 5126, vCount, "VEC3");

                // UVs (glTF has V=0 at top, Unity has V=0 at bottom -> flip V)
                byte[] uvBytes = new byte[vCount * 8];
                for (int v = 0; v < vCount; v++)
                {
                    Vector2 uv = md.UVs[v];
                    int uo = v * 8;
                    WriteFloatLE(uvBytes, uo, uv.x);
                    WriteFloatLE(uvBytes, uo + 4, 1f - uv.y);
                }
                int uvBv = AddBufferView(uvBytes, 34962);
                int uvAcc = AddAccessor(uvBv, 5126, vCount, "VEC2");

                int jointsAcc = -1;
                int weightsAcc = -1;
                int skinIdx = -1;

                if (useSkin)
                {
                    // Build valid joint list (map each bone index to glTF node index; fallback to root if null)
                    int boneCount = item.Bones.Length;
                    // glTF requires skin.joints to be unique. Several Unity bone slots can resolve to the same node
                    // (shared Transform, or a null bone falling back to the root), so collapse them into one joint.
                    var boneToJoint = new ushort[boneCount];
                    var jointNodes = new List<int>(boneCount);
                    var jointBindposeBone = new List<int>(boneCount);
                    var nodeToJoint = new Dictionary<int, int>();
                    for (int b = 0; b < boneCount; b++)
                    {
                        var bt = item.Bones[b];
                        int jNode = (bt != null && trToNodeIdx.TryGetValue(bt, out int ni)) ? ni : 0;
                        if (!nodeToJoint.TryGetValue(jNode, out int jSlot))
                        {
                            jSlot = jointNodes.Count;
                            nodeToJoint[jNode] = jSlot;
                            jointNodes.Add(jNode);
                            jointBindposeBone.Add(b);
                        }
                        else if (bt != null && item.Bones[jointBindposeBone[jSlot]] == null)
                        {
                            // Prefer the real bone's bindpose over a null-bone fallback sharing the same node.
                            jointBindposeBone[jSlot] = b;
                        }
                        boneToJoint[b] = (ushort)jSlot;
                    }
                    int jointCount = jointNodes.Count;

                    // JOINTS_0 (UNSIGNED_SHORT VEC4) and WEIGHTS_0 (FLOAT VEC4)
                    byte[] jBytes = new byte[vCount * 8];
                    byte[] wBytes = new byte[vCount * 16];
                    var infJ = new ushort[4];
                    var infW = new float[4];
                    for (int v = 0; v < vCount; v++)
                    {
                        var w = md.BoneWeights[v];
                        // Merge influences that resolve to the same joint (no duplicate joints per vertex),
                        // write unused slots as joint 0 / weight 0, and renormalize.
                        int infN = 0;
                        for (int infK = 0; infK < 4; infK++)
                        {
                            int bIdx; float bW;
                            switch (infK)
                            {
                                case 0: bIdx = w.boneIndex0; bW = w.weight0; break;
                                case 1: bIdx = w.boneIndex1; bW = w.weight1; break;
                                case 2: bIdx = w.boneIndex2; bW = w.weight2; break;
                                default: bIdx = w.boneIndex3; bW = w.weight3; break;
                            }
                            if (!(bW > 0f)) continue;
                            ushort jIdx = boneToJoint[Mathf.Clamp(bIdx, 0, boneCount - 1)];
                            int infF = -1;
                            for (int infM = 0; infM < infN; infM++)
                                if (infJ[infM] == jIdx) { infF = infM; break; }
                            if (infF >= 0) infW[infF] += bW;
                            else { infJ[infN] = jIdx; infW[infN] = bW; infN++; }
                        }
                        if (infN == 0)
                        {
                            infJ[0] = boneToJoint[Mathf.Clamp(w.boneIndex0, 0, boneCount - 1)];
                            infW[0] = 1f;
                            infN = 1;
                        }
                        float infSum = 0f;
                        for (int infK = 0; infK < infN; infK++) infSum += infW[infK];
                        for (int infK = 0; infK < 4; infK++)
                        {
                            ushort jOut = infK < infN ? infJ[infK] : (ushort)0;
                            float wOut = infK < infN ? infW[infK] / infSum : 0f;
                            WriteUInt16LE(jBytes, v * 8 + infK * 2, jOut);
                            WriteFloatLE(wBytes, v * 16 + infK * 4, wOut);
                        }
                    }
                    int jBv = AddBufferView(jBytes, 34962);
                    jointsAcc = AddAccessor(jBv, 5123, vCount, "VEC4");
                    int wBv = AddBufferView(wBytes, 34962);
                    weightsAcc = AddAccessor(wBv, 5126, vCount, "VEC4");

                    // inverseBindMatrices: conjugate M_unity by S = diag(-1,1,1,1) -> S * M * S, column-major!
                    byte[] ibmBytes = new byte[jointCount * 64];
                    for (int b = 0; b < jointCount; b++)
                    {
                        Matrix4x4 m = ConvertMatrixUnityToGltf(item.Bindposes[jointBindposeBone[b]]);
                        WriteMatrixColMajor(ibmBytes, b * 64, m);
                    }
                    int ibmBv = AddBufferView(ibmBytes, 0);
                    int ibmAcc = AddAccessor(ibmBv, 5126, jointCount, "MAT4");

                    var ssb = new StringBuilder();
                    ssb.Append($"{{\"inverseBindMatrices\":{ibmAcc},\"skeleton\":0,\"joints\":[");
                    for (int b = 0; b < jointCount; b++)
                    {
                        if (b > 0) ssb.Append(',');
                        ssb.Append(jointNodes[b]);
                    }
                    ssb.Append("]}");
                    skins.Add(ssb.ToString());
                    skinIdx = skins.Count - 1;
                }

                // Submesh primitives (flip triangle winding because we negated X!)
                var prims = new List<string>();
                for (int s = 0; s < md.SubMeshIndices.Length; s++)
                {
                    int[] tris = md.SubMeshIndices[s];
                    if (tris == null || tris.Length < 3) continue;

                    byte[] idxBuf = new byte[tris.Length * 4];
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int io = t * 4;
                        WriteUInt32LE(idxBuf, io, (uint)tris[t]);
                        WriteUInt32LE(idxBuf, io + 4, (uint)tris[t + 2]);
                        WriteUInt32LE(idxBuf, io + 8, (uint)tris[t + 1]);
                    }
                    int iBv = AddBufferView(idxBuf, 34963);
                    int iAcc = AddAccessor(iBv, 5125, tris.Length, "SCALAR");

                    Material mat = (item.Materials != null && s < item.Materials.Length) ? item.Materials[s] : null;
                    int matIdx = GetOrCreateMaterial(mat);

                    string skinAttrs = (jointsAcc >= 0 && weightsAcc >= 0)
                        ? $",\"JOINTS_0\":{jointsAcc},\"WEIGHTS_0\":{weightsAcc}"
                        : string.Empty;

                    prims.Add($"{{\"attributes\":{{\"POSITION\":{posAcc},\"NORMAL\":{nrmAcc},\"TEXCOORD_0\":{uvAcc}{skinAttrs}}},\"indices\":{iAcc},\"material\":{matIdx}}}");
                }

                if (prims.Count == 0) continue;

                string meshName = !string.IsNullOrEmpty(item.SharedMesh.name) ? item.SharedMesh.name : item.Renderer.gameObject.name;
                meshes.Add($"{{\"name\":{JsonStr(meshName)},\"primitives\":[{string.Join(",", prims)}]}}");
                int meshIdx = meshes.Count - 1;

                // Attach skinned meshes directly to root node (glTF 2.0 spec: skinned node transform is ignored),
                // and attach rigid static meshes directly to their exact Transform node in the skeleton!
                if (useSkin)
                {
                    extraChildNodes.Add((0, item.Renderer.gameObject.name + "_Mesh", meshIdx, skinIdx));
                }
                else if (trToNodeIdx.TryGetValue(item.Renderer.transform, out int ownerNodeIdx))
                {
                    if (!nodeMeshIdx.ContainsKey(ownerNodeIdx))
                        nodeMeshIdx[ownerNodeIdx] = meshIdx;
                    else
                        extraChildNodes.Add((ownerNodeIdx, item.Renderer.gameObject.name + "_Mesh", meshIdx, -1));
                }
                else
                {
                    extraChildNodes.Add((0, item.Renderer.gameObject.name + "_Mesh", meshIdx, -1));
                }
            }

            // Build children index lists for every node
            int baseNodeCount = allTransforms.Count;
            var childrenByNode = new Dictionary<int, List<int>>();
            for (int n = 1; n < baseNodeCount; n++)
            {
                Transform parent = allTransforms[n].parent;
                int pIdx = (parent != null && trToNodeIdx.TryGetValue(parent, out int found)) ? found : 0;
                if (!childrenByNode.TryGetValue(pIdx, out var list))
                {
                    list = new List<int>();
                    childrenByNode[pIdx] = list;
                }
                list.Add(n);
            }

            for (int e = 0; e < extraChildNodes.Count; e++)
            {
                int extraIdx = baseNodeCount + e;
                int pIdx = extraChildNodes[e].parentIdx;
                if (!childrenByNode.TryGetValue(pIdx, out var list))
                {
                    list = new List<int>();
                    childrenByNode[pIdx] = list;
                }
                list.Add(extraIdx);
            }

            // Serialize nodes
            var nodesJson = new List<string>(baseNodeCount + extraChildNodes.Count);
            for (int n = 0; n < baseNodeCount; n++)
            {
                Transform tr = allTransforms[n];
                Vector3 lp = (n == 0) ? Vector3.zero : tr.localPosition;
                Quaternion lr = (n == 0) ? Quaternion.identity : tr.localRotation;
                Vector3 ls = (n == 0) ? Vector3.one : tr.localScale;

                // Unity -> glTF coordinate conversion (mirror X)
                float tx = -lp.x, ty = lp.y, tz = lp.z;
                float qx = lr.x, qy = -lr.y, qz = -lr.z, qw = lr.w;
                float qLen = Mathf.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
                if (qLen > 1e-6f) { qx /= qLen; qy /= qLen; qz /= qLen; qw /= qLen; }
                else { qx = 0f; qy = 0f; qz = 0f; qw = 1f; }

                var nsb = new StringBuilder();
                nsb.Append($"{{\"name\":{JsonStr(tr.name)}");
                nsb.Append($",\"translation\":[{Fmt(tx)},{Fmt(ty)},{Fmt(tz)}]");
                nsb.Append($",\"rotation\":[{Fmt(qx)},{Fmt(qy)},{Fmt(qz)},{Fmt(qw)}]");
                nsb.Append($",\"scale\":[{Fmt(ls.x)},{Fmt(ls.y)},{Fmt(ls.z)}]");
                if (nodeMeshIdx.TryGetValue(n, out int mi))
                    nsb.Append($",\"mesh\":{mi}");
                if (nodeSkinIdx.TryGetValue(n, out int si))
                    nsb.Append($",\"skin\":{si}");
                if (childrenByNode.TryGetValue(n, out var ch) && ch.Count > 0)
                    nsb.Append($",\"children\":[{string.Join(",", ch)}]");
                nsb.Append('}');
                nodesJson.Add(nsb.ToString());
            }

            for (int e = 0; e < extraChildNodes.Count; e++)
            {
                var ex = extraChildNodes[e];
                string skinPart = ex.skinIdx >= 0 ? $",\"skin\":{ex.skinIdx}" : string.Empty;
                nodesJson.Add($"{{\"name\":{JsonStr(ex.name)},\"mesh\":{ex.meshIdx}{skinPart}}}");
            }

            // Assemble glTF 2.0 root JSON
            while ((bin.Position & 3) != 0) bw.Write((byte)0);
            byte[] binChunk = bin.ToArray();

            var rootJson = new StringBuilder();
            rootJson.Append("{\"asset\":{\"version\":\"2.0\",\"generator\":\"AgaViewer 3D Exporter\"}");
            rootJson.Append(",\"scene\":0,\"scenes\":[{\"nodes\":[0]}]");
            rootJson.Append($",\"nodes\":[{string.Join(",", nodesJson)}]");
            rootJson.Append($",\"meshes\":[{string.Join(",", meshes)}]");
            if (skins.Count > 0)
                rootJson.Append($",\"skins\":[{string.Join(",", skins)}]");
            if (materials.Count > 0)
                rootJson.Append($",\"materials\":[{string.Join(",", materials)}]");
            if (textures.Count > 0)
            {
                rootJson.Append(",\"samplers\":[{\"magFilter\":9729,\"minFilter\":9987,\"wrapS\":10497,\"wrapT\":10497}]");
                rootJson.Append($",\"textures\":[{string.Join(",", textures)}]");
                rootJson.Append($",\"images\":[{string.Join(",", images)}]");
            }
            rootJson.Append($",\"accessors\":[{string.Join(",", accessors)}]");
            rootJson.Append($",\"bufferViews\":[{string.Join(",", bufferViews)}]");
            rootJson.Append($",\"buffers\":[{{\"byteLength\":{binChunk.Length}}}]");
            rootJson.Append('}');

            byte[] jsonBytes = Encoding.UTF8.GetBytes(rootJson.ToString());
            int jsonPad = (4 - (jsonBytes.Length & 3)) & 3;
            int jsonChunkLen = jsonBytes.Length + jsonPad;
            int totalLength = 12 + 8 + jsonChunkLen + 8 + binChunk.Length;

            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
            using (var outBw = new BinaryWriter(fs))
            {
                // GLB Header
                outBw.Write(0x46546C67u); // "glTF"
                outBw.Write(2u);          // version 2
                outBw.Write((uint)totalLength);

                // JSON Chunk
                outBw.Write((uint)jsonChunkLen);
                outBw.Write(0x4E4F534Au); // "JSON"
                outBw.Write(jsonBytes);
                for (int p = 0; p < jsonPad; p++) outBw.Write((byte)0x20);

                // BIN Chunk
                outBw.Write((uint)binChunk.Length);
                outBw.Write(0x004E4942u); // "BIN\0"
                outBw.Write(binChunk);
            }
        }

        private static Matrix4x4 ConvertMatrixUnityToGltf(Matrix4x4 m)
        {
            // Similarity transform S * M * S with S = diag(-1, 1, 1, 1)
            Matrix4x4 r = m;
            r.m01 = -m.m01; r.m02 = -m.m02; r.m03 = -m.m03;
            r.m10 = -m.m10; r.m20 = -m.m20; r.m30 = -m.m30;
            return r;
        }

        private static void WriteMatrixColMajor(byte[] dst, int offset, Matrix4x4 m)
        {
            WriteFloatLE(dst, offset + 0, m.m00);
            WriteFloatLE(dst, offset + 4, m.m10);
            WriteFloatLE(dst, offset + 8, m.m20);
            WriteFloatLE(dst, offset + 12, m.m30);
            WriteFloatLE(dst, offset + 16, m.m01);
            WriteFloatLE(dst, offset + 20, m.m11);
            WriteFloatLE(dst, offset + 24, m.m21);
            WriteFloatLE(dst, offset + 28, m.m31);
            WriteFloatLE(dst, offset + 32, m.m02);
            WriteFloatLE(dst, offset + 36, m.m12);
            WriteFloatLE(dst, offset + 40, m.m22);
            WriteFloatLE(dst, offset + 44, m.m32);
            WriteFloatLE(dst, offset + 48, m.m03);
            WriteFloatLE(dst, offset + 52, m.m13);
            WriteFloatLE(dst, offset + 56, m.m23);
            WriteFloatLE(dst, offset + 60, m.m33);
        }

        // ==================== Posed Wavefront OBJ (+MTL+PNG) Writer ====================

        private static void WriteObjFile(GameObject root, List<RenderExportItem> items, string outputObjPath)
        {
            string dir = Path.GetDirectoryName(outputObjPath) ?? ".";
            // Referenced from inside the .obj/.mtl (mtllib / map_Kd): many importers split on whitespace, so keep these space-free.
            string baseName = NoSpaces(Path.GetFileNameWithoutExtension(outputObjPath));
            string mtlName = baseName + ".mtl";
            string mtlPath = Path.Combine(dir, mtlName);

            Matrix4x4 rootInv = root.transform.worldToLocalMatrix;

            var objSb = new StringBuilder(1024 * 1024);
            var mtlSb = new StringBuilder(16 * 1024);
            objSb.AppendLine("# Exported by AgaViewer — Alice Gear Aegis 3D Viewer");
            objSb.AppendLine($"mtllib {mtlName}");

            var writtenMats = new Dictionary<int, string>();
            var writtenTexFiles = new Dictionary<int, string>();

            int vOffset = 1;
            int vtOffset = 1;
            int vnOffset = 1;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var md = item.MeshData;
                int vCount = md.Positions.Length;

                // Compute posed vertex positions & normals in CharacterRoot local space
                var posedPos = new Vector3[vCount];
                var posedNrm = new Vector3[vCount];

                bool doCpuSkin = item.Skinned != null && md.HasSkinWeights && item.Bones != null && item.Bones.Length > 0 &&
                                 item.Bindposes != null && item.Bindposes.Length == item.Bones.Length;

                if (doCpuSkin)
                {
                    int bLen = item.Bones.Length;
                    var skinMats = new Matrix4x4[bLen];
                    for (int b = 0; b < bLen; b++)
                    {
                        skinMats[b] = item.Bones[b] != null
                            ? (rootInv * item.Bones[b].localToWorldMatrix * item.Bindposes[b])
                            : Matrix4x4.identity;
                    }

                    for (int v = 0; v < vCount; v++)
                    {
                        var bw = md.BoneWeights[v];
                        Vector3 p = md.Positions[v];
                        Vector3 n = md.Normals[v];
                        Vector3 outP = Vector3.zero;
                        Vector3 outN = Vector3.zero;

                        if (bw.weight0 > 0f && bw.boneIndex0 < bLen)
                        {
                            outP += skinMats[bw.boneIndex0].MultiplyPoint3x4(p) * bw.weight0;
                            outN += skinMats[bw.boneIndex0].MultiplyVector(n) * bw.weight0;
                        }
                        if (bw.weight1 > 0f && bw.boneIndex1 < bLen)
                        {
                            outP += skinMats[bw.boneIndex1].MultiplyPoint3x4(p) * bw.weight1;
                            outN += skinMats[bw.boneIndex1].MultiplyVector(n) * bw.weight1;
                        }
                        if (bw.weight2 > 0f && bw.boneIndex2 < bLen)
                        {
                            outP += skinMats[bw.boneIndex2].MultiplyPoint3x4(p) * bw.weight2;
                            outN += skinMats[bw.boneIndex2].MultiplyVector(n) * bw.weight2;
                        }
                        if (bw.weight3 > 0f && bw.boneIndex3 < bLen)
                        {
                            outP += skinMats[bw.boneIndex3].MultiplyPoint3x4(p) * bw.weight3;
                            outN += skinMats[bw.boneIndex3].MultiplyVector(n) * bw.weight3;
                        }
                        posedPos[v] = outP;
                        posedNrm[v] = outN.sqrMagnitude > 1e-6f ? outN.normalized : Vector3.up;
                    }
                }
                else
                {
                    Matrix4x4 toRoot = rootInv * item.Renderer.transform.localToWorldMatrix;
                    for (int v = 0; v < vCount; v++)
                    {
                        posedPos[v] = toRoot.MultiplyPoint3x4(md.Positions[v]);
                        Vector3 n = toRoot.MultiplyVector(md.Normals[v]);
                        posedNrm[v] = n.sqrMagnitude > 1e-6f ? n.normalized : Vector3.up;
                    }
                }

                string groupName = SanitizeToken(!string.IsNullOrEmpty(item.SharedMesh.name) ? item.SharedMesh.name : item.Renderer.gameObject.name);
                objSb.AppendLine($"o {groupName}_{i}");

                // Write vertices (mirror X for standard right-handed OBJ viewers like Blender)
                for (int v = 0; v < vCount; v++)
                {
                    Vector3 p = posedPos[v];
                    objSb.AppendLine($"v {Fmt(-p.x)} {Fmt(p.y)} {Fmt(p.z)}");
                }
                for (int v = 0; v < vCount; v++)
                {
                    Vector2 uv = md.UVs[v];
                    objSb.AppendLine($"vt {Fmt(uv.x)} {Fmt(uv.y)}");
                }
                for (int v = 0; v < vCount; v++)
                {
                    Vector3 n = posedNrm[v];
                    objSb.AppendLine($"vn {Fmt(-n.x)} {Fmt(n.y)} {Fmt(n.z)}");
                }

                for (int s = 0; s < md.SubMeshIndices.Length; s++)
                {
                    int[] tris = md.SubMeshIndices[s];
                    if (tris == null || tris.Length < 3) continue;

                    Material mat = (item.Materials != null && s < item.Materials.Length) ? item.Materials[s] : null;
                    string matKey = EnsureMtlMaterial(mat, dir, baseName, writtenMats, writtenTexFiles, mtlSb);
                    objSb.AppendLine($"usemtl {matKey}");

                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int a = tris[t] + vOffset;
                        int b = tris[t + 2] + vOffset; // flip winding because X was negated
                        int c = tris[t + 1] + vOffset;
                        int ta = tris[t] + vtOffset;
                        int tb = tris[t + 2] + vtOffset;
                        int tc = tris[t + 1] + vtOffset;
                        int na = tris[t] + vnOffset;
                        int nb = tris[t + 2] + vnOffset;
                        int nc = tris[t + 1] + vnOffset;
                        objSb.AppendLine($"f {a}/{ta}/{na} {b}/{tb}/{nb} {c}/{tc}/{nc}");
                    }
                }

                vOffset += vCount;
                vtOffset += vCount;
                vnOffset += vCount;
            }

            File.WriteAllText(mtlPath, mtlSb.ToString(), new UTF8Encoding(false));
            File.WriteAllText(outputObjPath, objSb.ToString(), new UTF8Encoding(false));
        }

        private static string EnsureMtlMaterial(
            Material mat,
            string dir,
            string baseName,
            Dictionary<int, string> writtenMats,
            Dictionary<int, string> writtenTexFiles,
            StringBuilder mtlSb)
        {
            int mid = mat != null ? mat.GetInstanceID() : 0;
            if (writtenMats.TryGetValue(mid, out string existing))
                return existing;

            string safeName = SanitizeToken(mat != null ? mat.name : "Default") + $"_{writtenMats.Count}";
            writtenMats[mid] = safeName;

            mtlSb.AppendLine($"newmtl {safeName}");
            mtlSb.AppendLine("Ka 0.2 0.2 0.2");
            mtlSb.AppendLine("Kd 1.0 1.0 1.0");
            mtlSb.AppendLine("Ks 0.0 0.0 0.0");
            mtlSb.AppendLine("d 1.0");

            Texture mainTex = GetMainTexture(mat);
            if (mainTex != null)
            {
                int tid = mainTex.GetInstanceID();
                if (!writtenTexFiles.TryGetValue(tid, out string texFile))
                {
                    byte[] png = ExtractTextureToPng(mainTex);
                    if (png != null && png.Length > 0)
                    {
                        texFile = $"{baseName}_{SanitizeToken(mainTex.name)}_{writtenTexFiles.Count}.png";
                        File.WriteAllBytes(Path.Combine(dir, texFile), png);
                        writtenTexFiles[tid] = texFile;
                    }
                }
                if (!string.IsNullOrEmpty(texFile))
                    mtlSb.AppendLine($"map_Kd {texFile}");
            }
            mtlSb.AppendLine();
            return safeName;
        }

        private static string Fmt(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            return v.ToString("0.######", CultureInfo.InvariantCulture);
        }

        // Full round-trip precision: accessor min/max must exactly enclose the stored float data.
        private static string FmtExact(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            return v.ToString("G9", CultureInfo.InvariantCulture);
        }

        private static string JsonStr(string s)
        {
            if (s == null) return "\"\"";
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ") + "\"";
        }

        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "actress";
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                    if (c == invalid[j]) { bad = true; break; }
                sb.Append(bad ? '_' : c);
            }
            string res = sb.ToString().Trim();
            return string.IsNullOrEmpty(res) ? "actress" : res;
        }

        private static string NoSpaces(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "actress";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsWhiteSpace(c) ? '_' : c);
            return sb.ToString();
        }

        private static string SanitizeToken(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "part";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }
    }
}

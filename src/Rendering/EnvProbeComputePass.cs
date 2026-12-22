using System;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Zero-allocation Compute replacements for MyEnvProbeProcessing.Prefilter and Blend:
    ///   - PrefilterFace: 64-sample (32 on Low) Hammersley GGX mip convolution matching SE 1.211's
    ///     exact cubemap_face_onb orientation, copied cleanly into Keen's prefiltered array via CopySubresourceRegion.
    ///   - BlendCubemap: single 6-face Compute dispatch per mip (eliminating Keen's per-mip new ISrvBindable[6/12]
    ///     heap allocations and 6-MRT RTV switches).
    /// </summary>
    public static class EnvProbeComputePass
    {
        public static bool PrefilterFace(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            int faceIndex,
            int skipMipLevels,
            Texture2D probeTex,
            ShaderResourceView probeCubeSrv,
            Texture2D prefilteredTex,
            RenderEngineConfig config,
            EngineGpuTimer timer = null)
        {
            bool touchedCompute;
            return PrefilterFace(device, ctx, res, faceIndex, skipMipLevels, probeTex, probeCubeSrv, prefilteredTex, config, out touchedCompute, timer);
        }

        public static bool PrefilterFace(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            int faceIndex,
            int skipMipLevels,
            Texture2D probeTex,
            ShaderResourceView probeCubeSrv,
            Texture2D prefilteredTex,
            RenderEngineConfig config,
            out bool touchedCompute,
            EngineGpuTimer timer = null)
        {
            touchedCompute = false;
            if (device == null || ctx == null || res == null || probeTex == null || probeCubeSrv == null || prefilteredTex == null || config == null)
                return false;
            if (faceIndex < 0 || faceIndex >= 6)
                return false;

            var probeDesc = probeTex.Description;
            var prefDesc = prefilteredTex.Description;
            int totalMips = prefDesc.MipLevels;
            int prefSize = prefDesc.Width;
            if (totalMips <= 0 || prefSize <= 0 || prefDesc.ArraySize < 6)
                return false;

            ProbeScratchSet scratch = res.EnsureProbeScratch(device, prefSize, totalMips, prefDesc.Format);
            if (scratch == null)
                return false;

            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.EnvProbe) : -1;
            var cs = ctx.ComputeShader;
            touchedCompute = true;

            try
            {
                // Standalone D3D11/WARP callers have no MyRenderContext: never leave a bound RTV aliasing a CS SRV
                ctx.OutputMerger.ResetTargets();
                // Mirror Keen's MyEnvProbeProcessing.Prefilter (lines 73-82): copy top un-filtered mip(s) directly
                int effectiveMips = totalMips - skipMipLevels;
                int curRes = prefSize;
                int copyMip = skipMipLevels + 1;
                while (copyMip-- > 0)
                {
                    curRes >>= 1;
                    if (copyMip < probeDesc.MipLevels && copyMip < totalMips)
                    {
                        int srcSub = Resource.CalculateSubResourceIndex(copyMip, faceIndex, probeDesc.MipLevels);
                        int dstSub = Resource.CalculateSubResourceIndex(copyMip, faceIndex, totalMips);
                        if (copyMip == 0)
                            ClampFaceMip0(ctx, res, faceIndex, probeCubeSrv, prefilteredTex, totalMips, probeDesc, config, scratch);
                        else
                            ctx.CopySubresourceRegion(probeTex, srcSub, null, prefilteredTex, dstSub);
                    }
                }

                if (effectiveMips <= 1)
                    return true;

                EnvProbeQualityParams q = RenderEngineMath.GetEnvProbeParams(config.Quality);
                cs.Set(res.EnvProbePrefilterCs);
                cs.SetShaderResource(0, probeCubeSrv);
                cs.SetSampler(0, res.LinearWrapSampler);

                for (int mipSlice = 1; mipSlice < effectiveMips; mipSlice++)
                {
                    int targetMip = mipSlice + skipMipLevels;
                    if (targetMip >= totalMips)
                        break;

                    int mipRes = Math.Max(1, curRes);
                    float gloss = 1.0f - (float)mipSlice / (float)(effectiveMips - 1);
                    var cb = new EnvProbePrefilterCbData
                    {
                        SampleCount = q.SampleCount,
                        EnvProbeRes = (uint)probeDesc.Width,
                        MipResolution = (uint)mipRes,
                        FaceId = (uint)faceIndex,
                        GlossBlend = gloss,
                        RoughnessAlpha = RenderEngineMath.RemapGlossToAlpha(gloss),
                    };
                    SharedRenderResources.UploadDynamicCb(ctx, res.EnvProbePrefilterCb, ref cb);

                    cs.SetConstantBuffer(0, res.EnvProbePrefilterCb);
                    cs.SetUnorderedAccessView(0, scratch.MipUavs[targetMip]);

                    int groups = RenderEngineMath.DispatchGroups(mipRes, 8);
                    ctx.Dispatch(groups, groups, 1);

                    cs.SetUnorderedAccessView(0, null);

                    int subIdx = Resource.CalculateSubResourceIndex(targetMip, faceIndex, totalMips);
                    ctx.CopySubresourceRegion(scratch.Tex, subIdx, null, prefilteredTex, subIdx);

                    curRes >>= 1;
                }

                return true;
            }
            finally
            {
                cs.Set(null);
                cs.SetConstantBuffer(0, null);
                cs.SetSampler(0, null);
                for (int i = 0; i < 4; i++)
                    cs.SetShaderResource(i, null);
                for (int i = 0; i < 5; i++)
                    cs.SetUnorderedAccessView(i, null);

                if (timer != null && timerSlot >= 0)
                    timer.EndLayer(ctx, EnginePassId.EnvProbe, timerSlot);
            }
        }

        static void ClampFaceMip0(DxDeviceContext ctx, SharedRenderResources res, int faceIndex, ShaderResourceView probeCubeSrv,
            Texture2D prefilteredTex, int totalMips, Texture2DDescription probeDesc, RenderEngineConfig config, ProbeScratchSet scratch)
        {
            EnvProbeQualityParams q = RenderEngineMath.GetEnvProbeParams(config.Quality);
            int mipRes = Math.Max(1, probeDesc.Width);
            var cb = new EnvProbePrefilterCbData
            {
                SampleCount = Math.Max(1u, (uint)Math.Min(4, q.SampleCount)),
                EnvProbeRes = (uint)probeDesc.Width,
                MipResolution = (uint)mipRes,
                FaceId = (uint)faceIndex,
                GlossBlend = 1.0f,
                RoughnessAlpha = 0.002f,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.EnvProbePrefilterCb, ref cb);
            var cs = ctx.ComputeShader;
            cs.Set(res.EnvProbePrefilterCs);
            cs.SetShaderResource(0, probeCubeSrv);
            cs.SetSampler(0, res.LinearWrapSampler);
            cs.SetConstantBuffer(0, res.EnvProbePrefilterCb);
            cs.SetUnorderedAccessView(0, scratch.MipUavs[0]);
            int groups = RenderEngineMath.DispatchGroups(mipRes, 8);
            ctx.Dispatch(groups, groups, 1);
            cs.SetUnorderedAccessView(0, null);
            int subIdx = Resource.CalculateSubResourceIndex(0, faceIndex, totalMips);
            ctx.CopySubresourceRegion(scratch.Tex, subIdx, null, prefilteredTex, subIdx);
        }

        public static bool BlendCubemap(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            bool useFactor,
            Texture2D dstTex,
            Texture2D src0Tex,
            Texture2D src1Tex,
            float blendStrength,
            float blendFactor,
            EngineGpuTimer timer = null)
        {
            bool touchedCompute;
            return BlendCubemap(device, ctx, res, useFactor, dstTex, src0Tex, src1Tex, blendStrength, blendFactor, out touchedCompute, timer);
        }

        public static bool BlendCubemap(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            bool useFactor,
            Texture2D dstTex,
            Texture2D src0Tex,
            Texture2D src1Tex,
            float blendStrength,
            float blendFactor,
            out bool touchedCompute,
            EngineGpuTimer timer = null)
        {
            touchedCompute = false;
            if (device == null || ctx == null || res == null || dstTex == null || src0Tex == null)
                return false;

            if (useFactor && blendFactor >= 1.0f)
                return true; // Exact parity with MyEnvProbeProcessing.Blend line 137

            if (useFactor && src1Tex == null)
                return false;

            var dstDesc = dstTex.Description;
            int totalMips = useFactor ? Math.Min(dstDesc.MipLevels, src1Tex.Description.MipLevels) : Math.Min(dstDesc.MipLevels, src0Tex.Description.MipLevels);
            int faceCount = Math.Min(6, dstDesc.ArraySize);
            if (totalMips <= 0 || dstDesc.Width <= 0 || faceCount <= 0)
                return false;

            ProbeScratchSet scratch = res.EnsureProbeScratch(device, dstDesc.Width, dstDesc.MipLevels, dstDesc.Format);
            if (scratch == null)
                return false;

            ShaderResourceView src0ArrSrv = res.GetOrCreateTex2DArraySrv(device, src0Tex);
            ShaderResourceView src1ArrSrv = useFactor ? res.GetOrCreateTex2DArraySrv(device, src1Tex) : src0ArrSrv;
            ShaderResourceView prevDstArrSrv = res.GetOrCreateTex2DArraySrv(device, dstTex);
            if (src0ArrSrv == null || src1ArrSrv == null || prevDstArrSrv == null)
                return false;

            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.EnvProbe) : -1;
            var cs = ctx.ComputeShader;
            touchedCompute = true;

            try
            {
                ctx.OutputMerger.ResetTargets();
                cs.Set(res.EnvProbeBlendCs);
                cs.SetShaderResource(0, src0ArrSrv);
                cs.SetShaderResource(1, src1ArrSrv);
                cs.SetShaderResource(2, prevDstArrSrv);

                int mipRes = dstDesc.Width;
                for (int m = 0; m < totalMips; m++)
                {
                    int curRes = Math.Max(1, mipRes);
                    var cb = new EnvProbeBlendCbData
                    {
                        MipResolution = (uint)curRes,
                        UseFactor = useFactor ? 1u : 0u,
                        Factor = blendFactor,
                        BlendStrength = blendStrength,
                        MipLevel = (uint)m,
                        FaceCount = (uint)faceCount,
                    };
                    SharedRenderResources.UploadDynamicCb(ctx, res.EnvProbeBlendCb, ref cb);

                    cs.SetConstantBuffer(0, res.EnvProbeBlendCb);
                    cs.SetUnorderedAccessView(0, scratch.MipUavs[m]);

                    int groups = RenderEngineMath.DispatchGroups(curRes, 8);
                    ctx.Dispatch(groups, groups, faceCount);

                    cs.SetUnorderedAccessView(0, null);

                    // Copy all 6 faces of this mip cleanly back into Keen's dst cubemap
                    for (int f = 0; f < faceCount; f++)
                    {
                        int subIdx = Resource.CalculateSubResourceIndex(m, f, dstDesc.MipLevels);
                        ctx.CopySubresourceRegion(scratch.Tex, subIdx, null, dstTex, subIdx);
                    }

                    mipRes >>= 1;
                }

                return true;
            }
            finally
            {
                cs.Set(null);
                cs.SetConstantBuffer(0, null);
                cs.SetSampler(0, null);
                for (int i = 0; i < 4; i++)
                    cs.SetShaderResource(i, null);
                for (int i = 0; i < 5; i++)
                    cs.SetUnorderedAccessView(i, null);

                if (timer != null && timerSlot >= 0)
                    timer.EndLayer(ctx, EnginePassId.EnvProbe, timerSlot);
            }
        }
    }
}

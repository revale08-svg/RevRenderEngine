using System;
using SharpDX.Direct3D11;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    public static class DepthPyramidPass
    {
        public static bool EnsureBuilt(DxDevice device, DxDeviceContext ctx, SharedRenderResources res,
            ShaderResourceView nativeDepthSrv, int width, int height, ref Matrix projection,
            out bool builtNow, out bool touchedCompute)
        {
            builtNow = false;
            touchedCompute = false;
            if (device == null || ctx == null || res == null || nativeDepthSrv == null
                || width <= 0 || height <= 0 || !res.EnsureScreenTargets(device, width, height))
                return false;

            long frameGen = res.CurrentFrameGeneration;
            IntPtr contextPtr = ctx.NativePointer;
            IntPtr depthPtr = nativeDepthSrv.NativePointer;
            if (res.IsDepthPyramidValid(frameGen, contextPtr, depthPtr, width, height))
                return true;

            // Rebuilding the shared texture invalidates any previous stamp, even if dispatch fails.
            res.InvalidateDepthPyramid();
            var cb = new DepthPyramidCbData
            {
                FullWidth = (uint)width,
                FullHeight = (uint)height,
                Proj33 = projection.M33,
                Proj43 = projection.M43,
                SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                MaxLinearDepth = RenderEngineMath.MaxLinearDepth,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.DepthPyramidCb, ref cb);

            var cs = ctx.ComputeShader;
            int minDim = Math.Min(width, height);
            touchedCompute = true;
            try
            {
                cs.Set(res.DepthPyramidCs);
                cs.SetConstantBuffer(0, res.DepthPyramidCb);
                cs.SetShaderResource(0, nativeDepthSrv);
                for (int m = 0; m < SharedRenderResources.DepthPyramidMips; ++m)
                {
                    // SharedRenderResources repeats the last useful mip for tiny targets.
                    // Bind it only once; overlapping UAVs are invalid in D3D11.
                    cs.SetUnorderedAccessView(m, (minDim >> m) != 0 ? res.DepthPyramidMipUavs[m] : null);
                }
                ctx.Dispatch(RenderEngineMath.DispatchGroups(width, 32), RenderEngineMath.DispatchGroups(height, 32), 1);
            }
            catch
            {
                return false;
            }
            finally
            {
                for (int m = 0; m < SharedRenderResources.DepthPyramidMips; ++m)
                    cs.SetUnorderedAccessView(m, null);
                cs.SetShaderResource(0, null);
                cs.SetConstantBuffer(0, null);
                cs.Set(null);
            }

            res.MarkDepthPyramidBuilt(frameGen, contextPtr, depthPtr, width, height);
            if (res.HasOpaqueDepthPyramidForFrame(frameGen, width, height))
                SharedBusPublisher.PublishDepthPyramid(device, res, width, height, SharedRenderResources.DepthPyramidMips);
            builtNow = true;
            return true;
        }
    }
}

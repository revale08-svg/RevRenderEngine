using System;
using RevRenderBus;
using SharpDX.DXGI;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.RenderEngine
{
    /// <summary>
    /// RevRenderBus v0.3.2 shared-resource publications of RevRenderEngine. All bags and metadata arrays are preallocated once
    /// and refreshed in place (0 B/frame in steady state). Every publication is revoked on disable / unload / device change / Dispose.
    /// Bus calls are no-ops when the bus is not attached (offline tests, WARP gate, v0.3.1 host).
    /// </summary>
    public static class SharedBusPublisher
    {
        const string Owner = RenderEngineSlotMap.BusOwner;
        public const string KeyRoomMaskDemand = "RevRenderEngine/RoomMaskDemand";
        public const string KeyEclipseState = "RevRenderEngine/EclipseState";

        static readonly object Sync = new object();
        static readonly float[] PyramidMeta = new float[4];
        static readonly float[] DemandMeta = { 1.0f };
        static readonly float[] NightMeta = new float[NightSkyState.FloatCount];
        static readonly float[] EclipseMeta = { 1.0f, 1.0f, 1.0f, 1.0f };
        static object[] _pyramidBag;
        static object[] _demandBag;
        static object[] _nightBag;
        static object[] _eclipseBag;
        static bool _pyramidPublished;
        static bool _demandPublished;
        static bool _nightPublished;
        static bool _eclipsePublished;

        public static bool PyramidPublished { get { return _pyramidPublished; } }
        public static bool DemandPublished { get { return _demandPublished; } }
        public static bool NightPublished { get { return _nightPublished; } }
        public static bool EclipsePublished { get { return _eclipsePublished; } }

        /// <summary>Same-frame publication of the 5-mip R16G16_Float opaque depth pyramid (.r linear Z, .g conservative min-Z).</summary>
        public static void PublishDepthPyramid(DxDevice device, SharedRenderResources res, int width, int height, int mipCount)
        {
            if (!RenderBus.SupportsSharedResources || device == null || res == null) return;
            if (mipCount <= 0) mipCount = SharedRenderResources.DepthPyramidMips;
            ShaderResourceView srv = res.DepthPyramidSrv;
            if (srv == null || srv.IsDisposed || srv.NativePointer == IntPtr.Zero || width <= 0 || height <= 0) return;
            if (!res.HasOpaqueDepthPyramidForFrame(res.CurrentFrameGeneration, width, height)) return;
            lock (Sync)
            {
                PyramidMeta[0] = width;
                PyramidMeta[1] = height;
                PyramidMeta[2] = 1.0f / width;
                PyramidMeta[3] = 1.0f / height;
                if (_pyramidBag == null)
                    _pyramidBag = SharedResourceBag.Create(Owner, SharedResourceKind.Texture2D, device.NativePointer, srv.NativePointer, srv,
                        width, height, mipCount, (int)Format.R16G16_Float, 0, 0, width, height, PyramidMeta);
                else
                    SharedResourceBag.UpdateInPlace(_pyramidBag, Owner, SharedResourceKind.Texture2D, device.NativePointer, srv.NativePointer, srv,
                        width, height, mipCount, (int)Format.R16G16_Float, 0, 0, width, height, PyramidMeta);
                _pyramidPublished = RenderBus.PublishSharedResource(Owner, SharedResourceKeys.OpaqueDepthPyramid, _pyramidBag);
            }
        }

        public static void RevokeDepthPyramid()
        {
            if (!_pyramidPublished) return;
            lock (Sync)
            {
                RenderBus.RevokeSharedResource(Owner, SharedResourceKeys.OpaqueDepthPyramid);
                _pyramidPublished = false;
            }
        }

        /// <summary>Scalar-only demand flag: tells RevaleWeather to keep its clear-day AirtightRoomScanner / RoomMask alive.</summary>
        public static void PublishRoomMaskDemand()
        {
            if (!RenderBus.SupportsSharedResources) return;
            lock (Sync)
            {
                if (_demandBag == null)
                    _demandBag = SharedResourceBag.Create(Owner, SharedResourceKind.ScalarDataOnly, IntPtr.Zero, IntPtr.Zero, null, 0, 0, 0, 0, 0, 0, 0, 0, DemandMeta);
                _demandPublished = RenderBus.PublishSharedResource(Owner, KeyRoomMaskDemand, _demandBag);
            }
        }

        public static void RevokeRoomMaskDemand()
        {
            if (!_demandPublished) return;
            lock (Sync)
            {
                RenderBus.RevokeSharedResource(Owner, KeyRoomMaskDemand);
                _demandPublished = false;
            }
        }

        public static void PublishNightSky(ref NightSkyState state)
        {
            if (!RenderBus.SupportsSharedResources) return;
            lock (Sync)
            {
                state.WriteTo(NightMeta);
                if (_nightBag == null)
                    _nightBag = SharedResourceBag.Create(Owner, SharedResourceKind.ScalarDataOnly, IntPtr.Zero, IntPtr.Zero, null, 0, 0, 0, 0, 0, 0, 0, 0, NightMeta);
                _nightPublished = RenderBus.PublishSharedResource(Owner, SharedResourceKeys.NightSkyState, _nightBag);
            }
        }

        public static void RevokeNightSky()
        {
            if (!_nightPublished) return;
            lock (Sync)
            {
                RenderBus.RevokeSharedResource(Owner, SharedResourceKeys.NightSkyState);
                _nightPublished = false;
            }
        }

        /// <summary>BT-1B scalar-only publication: float[4] = { transmittance, tintR, tintG, tintB } at the camera (0 B/frame, preallocated).</summary>
        public static void PublishEclipseState(ref EclipseEvalResult state)
        {
            if (!RenderBus.SupportsSharedResources) return;
            lock (Sync)
            {
                EclipseMeta[0] = state.Transmittance;
                EclipseMeta[1] = state.TintR;
                EclipseMeta[2] = state.TintG;
                EclipseMeta[3] = state.TintB;
                if (_eclipseBag == null)
                    _eclipseBag = SharedResourceBag.Create(Owner, SharedResourceKind.ScalarDataOnly, IntPtr.Zero, IntPtr.Zero, null, 0, 0, 0, 0, 0, 0, 0, 0, EclipseMeta);
                _eclipsePublished = RenderBus.PublishSharedResource(Owner, KeyEclipseState, _eclipseBag);
            }
        }

        public static void RevokeEclipseState()
        {
            if (!_eclipsePublished) return;
            lock (Sync)
            {
                RenderBus.RevokeSharedResource(Owner, KeyEclipseState);
                _eclipsePublished = false;
            }
        }

        public static void RevokeAll()
        {
            RevokeDepthPyramid();
            RevokeRoomMaskDemand();
            RevokeNightSky();
            RevokeEclipseState();
        }
    }
}

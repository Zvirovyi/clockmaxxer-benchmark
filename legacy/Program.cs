using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuBoostSpikeBench
{
    // =========================================================================
    // AMD ADL2 Telemetry (atiadlxx.dll)
    // =========================================================================
    internal sealed class AdlTelemetry : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ADL_MAIN_MALLOC_CALLBACK(int size);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Create(ADL_MAIN_MALLOC_CALLBACK callback, int enumConnectedAdapters, out IntPtr context);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Destroy(IntPtr context);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct AdapterInfo
        {
            public int Size;
            public int AdapterIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string UDID;
            public int BusNumber;
            public int DeviceNumber;
            public int FunctionNumber;
            public int VendorID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AdapterName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DisplayName;
            public int Present;
            public int Exist;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverPathExt;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string PNPString;
            public int OSDisplayIndex;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int inputSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLSingleSensorData { public int supported; public int value; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLPMLogDataOutput
        {
            public int size;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ADLSingleSensorData[] sensors;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref ADLPMLogDataOutput data);

        private static readonly ADL_MAIN_MALLOC_CALLBACK MallocCb = size => Marshal.AllocHGlobal(size);

        private IntPtr _ctx = IntPtr.Zero;
        private int _adapterIndex = 0;
        public string AdapterName { get; private set; }
        public bool Available { get; private set; }

        public AdlTelemetry()
        {
            AdapterName = "Unknown AMD GPU";
            try
            {
                if (ADL2_Main_Control_Create(MallocCb, 1, out _ctx) != 0 || _ctx == IntPtr.Zero) return;
                int n;
                if (ADL2_Adapter_NumberOfAdapters_Get(_ctx, out n) == 0 && n > 0)
                {
                    int sz = Marshal.SizeOf(typeof(AdapterInfo));
                    IntPtr buf = Marshal.AllocHGlobal(sz * n);
                    try
                    {
                        if (ADL2_Adapter_AdapterInfo_Get(_ctx, buf, sz * n) == 0)
                        {
                            for (int i = 0; i < n; i++)
                            {
                                var info = (AdapterInfo)Marshal.PtrToStructure(IntPtr.Add(buf, i * sz), typeof(AdapterInfo));
                                if (info.Present != 0 && !string.IsNullOrEmpty(info.AdapterName))
                                {
                                    _adapterIndex = info.AdapterIndex;
                                    AdapterName = info.AdapterName;
                                    break;
                                }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                Available = true;
            }
            catch { Available = false; }
        }

        public struct Sample
        {
            public double TimeSec;
            public string Phase;
            public int GfxClkMHz;
            public int MemClkMHz;
            public int GfxActivityPct;
            public int MemActivityPct;
            public int VoltageMv;
            public int BoardPowerW;
            public int EdgeTempC;
            public int HotspotTempC;
            public int MemTempC;
            public int FanRpm;
        }

        public bool TryRead(double timeSec, string phase, out Sample s)
        {
            s = new Sample { TimeSec = timeSec, Phase = phase };
            if (!Available) return false;

            var pm = new ADLPMLogDataOutput { sensors = new ADLSingleSensorData[256] };
            if (ADL2_New_QueryPMLogData_Get(_ctx, _adapterIndex, ref pm) != 0) return false;

            s.GfxClkMHz      = pm.sensors[1].supported  != 0 ? pm.sensors[1].value  : 0;
            s.MemClkMHz      = pm.sensors[2].supported  != 0 ? pm.sensors[2].value  : 0;
            s.EdgeTempC      = pm.sensors[8].supported  != 0 ? pm.sensors[8].value  : 0;
            s.MemTempC       = pm.sensors[9].supported  != 0 ? pm.sensors[9].value  : 0;
            s.FanRpm         = pm.sensors[14].supported != 0 ? pm.sensors[14].value : 0;
            s.GfxActivityPct = pm.sensors[19].supported != 0 ? pm.sensors[19].value : 0;
            s.MemActivityPct = pm.sensors[20].supported != 0 ? pm.sensors[20].value : 0;
            s.VoltageMv      = pm.sensors[21].supported != 0 ? pm.sensors[21].value : 0;
            s.HotspotTempC   = pm.sensors[27].supported != 0 ? pm.sensors[27].value : 0;
            if (pm.sensors[73].supported != 0 && pm.sensors[73].value > 0)
                s.BoardPowerW = pm.sensors[73].value;
            else if (pm.sensors[23].supported != 0)
                s.BoardPowerW = pm.sensors[23].value;

            return true;
        }

        public void Dispose()
        {
            if (_ctx != IntPtr.Zero)
            {
                try { ADL2_Main_Control_Destroy(_ctx); } catch { }
                _ctx = IntPtr.Zero;
            }
        }
    }

    // =========================================================================
    // Direct3D 11 Compute + Offscreen Graphics Engine (v3: Vdroop & Critical Path)
    // =========================================================================
    internal sealed class D3D11BenchEngine : IDisposable
    {
        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const int D3D11_SDK_VERSION = 7;
        private const int D3D11_USAGE_DEFAULT = 0;
        private const int D3D11_USAGE_STAGING = 3;
        private const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
        private const uint D3D11_BIND_RENDER_TARGET = 0x20;
        private const uint D3D11_BIND_UNORDERED_ACCESS = 0x80;
        private const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
        private const uint D3D11_CPU_ACCESS_READ = 0x20000;
        private const uint D3D11_RESOURCE_MISC_BUFFER_STRUCTURED = 0x40;
        private const int D3D11_UAV_DIMENSION_BUFFER = 1;
        private const int D3D11_QUERY_EVENT = 0;
        private const int D3D11_MAP_READ = 1;
        private const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
        private const int D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

        public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        public const int DXGI_ERROR_DEVICE_HUNG    = unchecked((int)0x887A0006);
        public const int DXGI_ERROR_DEVICE_RESET   = unchecked((int)0x887A0007);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter, int DriverType, IntPtr Software, uint Flags,
            [In] int[] pFeatureLevels, uint FeatureLevels, uint SDKVersion,
            out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
        private static extern int D3DCompile(
            byte[] pSrcData, UIntPtr SrcDataSize, string pSourceName,
            IntPtr pDefines, IntPtr pInclude, string pEntrypoint, string pTarget,
            uint Flags1, uint Flags2, out IntPtr ppCode, out IntPtr ppErrorMsgs);

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_BUFFER_DESC
        {
            public uint ByteWidth; public int Usage; public uint BindFlags;
            public uint CPUAccessFlags; public uint MiscFlags; public uint StructureByteStride;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SAMPLE_DESC { public uint Count; public uint Quality; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format;
            public DXGI_SAMPLE_DESC SampleDesc;
            public int Usage; public uint BindFlags, CPUAccessFlags, MiscFlags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_SUBRESOURCE_DATA { public IntPtr pSysMem; public uint SysMemPitch, SysMemSlicePitch; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_BUFFER_UAV { public uint FirstElement, NumElements, Flags; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_UNORDERED_ACCESS_VIEW_DESC { public uint Format; public int ViewDimension; public D3D11_BUFFER_UAV Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_QUERY_DESC { public int Query; public uint MiscFlags; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_VIEWPORT { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_SAMPLER_DESC
        {
            public int Filter, AddressU, AddressV, AddressW;
            public float MipLODBias; public uint MaxAnisotropy; public int ComparisonFunc;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public float[] BorderColor;
            public float MinLOD, MaxLOD;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_RENDER_TARGET_BLEND_DESC
        {
            public int BlendEnable, SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha;
            public byte RenderTargetWriteMask;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_BLEND_DESC
        {
            public int AlphaToCoverageEnable, IndependentBlendEnable;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public D3D11_RENDER_TARGET_BLEND_DESC[] RenderTarget;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE { public IntPtr pData; public uint RowPitch, DepthPitch; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr BlobGetPtrDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate UIntPtr BlobGetSizeDel(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateBufferDel(IntPtr dev, ref D3D11_BUFFER_DESC desc, IntPtr initData, out IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTex2DDel(IntPtr dev, ref D3D11_TEXTURE2D_DESC desc, IntPtr initData, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSrvDel(IntPtr dev, IntPtr res, IntPtr desc, out IntPtr srv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateUavDel(IntPtr dev, IntPtr res, ref D3D11_UNORDERED_ACCESS_VIEW_DESC desc, out IntPtr uav);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRtvDel(IntPtr dev, IntPtr res, IntPtr desc, out IntPtr rtv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVsDel(IntPtr dev, IntPtr code, UIntPtr len, IntPtr link, out IntPtr vs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreatePsDel(IntPtr dev, IntPtr code, UIntPtr len, IntPtr link, out IntPtr ps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCsDel(IntPtr dev, IntPtr code, UIntPtr len, IntPtr link, out IntPtr cs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateBlendDel(IntPtr dev, ref D3D11_BLEND_DESC desc, out IntPtr bs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSamplerDel(IntPtr dev, ref D3D11_SAMPLER_DESC desc, out IntPtr ss);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueryDel(IntPtr dev, ref D3D11_QUERY_DESC desc, out IntPtr query);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDeviceRemovedReasonDel(IntPtr dev);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetCBsDel(IntPtr ctx, uint slot, uint num, [In] IntPtr[] bufs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void PSSetSrvsDel(IntPtr ctx, uint slot, uint num, [In] IntPtr[] srvs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetShaderDel(IntPtr ctx, IntPtr sh, IntPtr cls, uint numCls);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void PSSetSamplersDel(IntPtr ctx, uint slot, uint num, [In] IntPtr[] samps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawDel(IntPtr ctx, uint vertexCount, uint startVertex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapDel(IntPtr ctx, IntPtr res, uint sub, int mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapDel(IntPtr ctx, IntPtr res, uint sub);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void IASetTopologyDel(IntPtr ctx, int topo);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EndDel(IntPtr ctx, IntPtr async);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDataDel(IntPtr ctx, IntPtr async, IntPtr pData, uint dataSize, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetRtvsDel(IntPtr ctx, uint num, [In] IntPtr[] rtvs, IntPtr dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetBlendDel(IntPtr ctx, IntPtr bs, [In] float[] factor, uint mask);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DispatchDel(IntPtr ctx, uint x, uint y, uint z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetViewportsDel(IntPtr ctx, uint num, [In] D3D11_VIEWPORT[] vps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr ctx, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UpdateSubresourceDel(IntPtr ctx, IntPtr res, uint sub, IntPtr box, IntPtr srcData, uint rowPitch, uint depthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CSSetUavDel(IntPtr ctx, uint slot, uint num, [In] IntPtr[] uavs, IntPtr counts);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void FlushDel(IntPtr ctx);

        private IntPtr _device, _context;
        private IntPtr _buffer, _uav, _cbuffer, _eventQuery;
        private IntPtr _verifyBuf, _verifyUav, _verifyStaging;
        private IntPtr _rtTex, _rtv, _srcTex, _srcSrv, _sampler, _blendAdditive;
        private IntPtr _csUltraLight, _csLight, _csShockSfu, _csHeavy, _csVerify;
        private IntPtr _vsFullscreen, _psLightGfx, _vsParticles, _psParticles;

        public const int BufferElements = 1024 * 1024;
        public const int VerifyElements = 8192;
        private const uint RenderW = 2560;
        private const uint RenderH = 1440;

        private static T GetVtbl<T>(IntPtr comObj, int index) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comObj);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero) { GetVtbl<ReleaseDel>(ptr, 2)(ptr); ptr = IntPtr.Zero; }
        }

        private static void ThrowIfFailed(int hr, string name)
        {
            if (hr < 0) throw new Exception(string.Format("{0} failed: 0x{1:X8}", name, hr));
        }

        public D3D11BenchEngine()
        {
            int[] levels = { 0xb100, 0xb000 };
            int fl;
            ThrowIfFailed(D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, 0,
                levels, (uint)levels.Length, D3D11_SDK_VERSION, out _device, out fl, out _context), "D3D11CreateDevice");

            var createBuf = GetVtbl<CreateBufferDel>(_device, 3);
            var createTex = GetVtbl<CreateTex2DDel>(_device, 5);
            var createSrv = GetVtbl<CreateSrvDel>(_device, 7);
            var createUav = GetVtbl<CreateUavDel>(_device, 8);
            var createRtv = GetVtbl<CreateRtvDel>(_device, 9);
            var createBs  = GetVtbl<CreateBlendDel>(_device, 20);
            var createSs  = GetVtbl<CreateSamplerDel>(_device, 23);
            var createQ   = GetVtbl<CreateQueryDel>(_device, 24);

            var bdesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(BufferElements * 16), Usage = D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_UNORDERED_ACCESS, MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = 16
            };
            ThrowIfFailed(createBuf(_device, ref bdesc, IntPtr.Zero, out _buffer), "CreateBuffer");
            var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
            {
                Format = 0, ViewDimension = D3D11_UAV_DIMENSION_BUFFER,
                Buffer = new D3D11_BUFFER_UAV { FirstElement = 0, NumElements = BufferElements }
            };
            ThrowIfFailed(createUav(_device, _buffer, ref uavDesc, out _uav), "CreateUAV");

            var vdesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(VerifyElements * 4), Usage = D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_UNORDERED_ACCESS, MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = 4
            };
            ThrowIfFailed(createBuf(_device, ref vdesc, IntPtr.Zero, out _verifyBuf), "CreateVerifyBuf");
            var vuavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
            {
                Format = 0, ViewDimension = D3D11_UAV_DIMENSION_BUFFER,
                Buffer = new D3D11_BUFFER_UAV { FirstElement = 0, NumElements = VerifyElements }
            };
            ThrowIfFailed(createUav(_device, _verifyBuf, ref vuavDesc, out _verifyUav), "CreateVerifyUAV");

            var sdesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(VerifyElements * 4), Usage = D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_READ
            };
            ThrowIfFailed(createBuf(_device, ref sdesc, IntPtr.Zero, out _verifyStaging), "CreateVerifyStaging");

            var cbDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = 16, Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_CONSTANT_BUFFER
            };
            ThrowIfFailed(createBuf(_device, ref cbDesc, IntPtr.Zero, out _cbuffer), "CreateCBuffer");

            var rtDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = RenderW, Height = RenderH, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE
            };
            ThrowIfFailed(createTex(_device, ref rtDesc, IntPtr.Zero, out _rtTex), "CreateRT");
            ThrowIfFailed(createRtv(_device, _rtTex, IntPtr.Zero, out _rtv), "CreateRTV");

            const int texSize = 512;
            byte[] texBytes = new byte[texSize * texSize * 4];
            new Random(1337).NextBytes(texBytes);
            GCHandle hTex = GCHandle.Alloc(texBytes, GCHandleType.Pinned);
            try
            {
                var srcDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = texSize, Height = texSize, MipLevels = 1, ArraySize = 1,
                    Format = DXGI_FORMAT_R8G8B8A8_UNORM, SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                    Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_SHADER_RESOURCE
                };
                var init = new D3D11_SUBRESOURCE_DATA { pSysMem = hTex.AddrOfPinnedObject(), SysMemPitch = texSize * 4 };
                GCHandle hInit = GCHandle.Alloc(init, GCHandleType.Pinned);
                try { ThrowIfFailed(createTex(_device, ref srcDesc, hInit.AddrOfPinnedObject(), out _srcTex), "CreateSrcTex"); }
                finally { hInit.Free(); }
            }
            finally { hTex.Free(); }
            ThrowIfFailed(createSrv(_device, _srcTex, IntPtr.Zero, out _srcSrv), "CreateSRV");

            var sampDesc = new D3D11_SAMPLER_DESC
            {
                Filter = 0x15, AddressU = 1, AddressV = 1, AddressW = 1,
                MaxAnisotropy = 1, ComparisonFunc = 1, BorderColor = new float[4], MaxLOD = float.MaxValue
            };
            ThrowIfFailed(createSs(_device, ref sampDesc, out _sampler), "CreateSampler");

            var bld = new D3D11_BLEND_DESC { RenderTarget = new D3D11_RENDER_TARGET_BLEND_DESC[8] };
            bld.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
            {
                BlendEnable = 1, SrcBlend = 5, DestBlend = 2, BlendOp = 1,
                SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1, RenderTargetWriteMask = 0xF
            };
            ThrowIfFailed(createBs(_device, ref bld, out _blendAdditive), "CreateBlend");

            var qDesc = new D3D11_QUERY_DESC { Query = D3D11_QUERY_EVENT };
            ThrowIfFailed(createQ(_device, ref qDesc, out _eventQuery), "CreateQuery");

            _csUltraLight = CompileShader(ShaderUltraLight, "CSMain", "cs_5_0", 18);
            _csLight      = CompileShader(ShaderLight, "CSMain", "cs_5_0", 18);
            _csShockSfu   = CompileShader(ShaderShockSfu, "CSMain", "cs_5_0", 18);
            _csHeavy      = CompileShader(ShaderHeavy, "CSMain", "cs_5_0", 18);
            _csVerify     = CompileShader(ShaderVerify, "CSMain", "cs_5_0", 18);
            _vsFullscreen = CompileShader(ShaderGfxLight, "VSMain", "vs_5_0", 12);
            _psLightGfx   = CompileShader(ShaderGfxLight, "PSMain", "ps_5_0", 15);
            _vsParticles  = CompileShader(ShaderGfxParticles, "VSMain", "vs_5_0", 12);
            _psParticles  = CompileShader(ShaderGfxParticles, "PSMain", "ps_5_0", 15);
        }

        private IntPtr CompileShader(string hlsl, string entry, string target, int createVtblIndex)
        {
            byte[] src = Encoding.ASCII.GetBytes(hlsl);
            IntPtr code, err;
            int hr = D3DCompile(src, (UIntPtr)src.Length, "bench.hlsl", IntPtr.Zero, IntPtr.Zero,
                                entry, target, 1 << 15, 0, out code, out err);
            if (hr < 0)
            {
                string msg = err != IntPtr.Zero ? Marshal.PtrToStringAnsi(GetVtbl<BlobGetPtrDel>(err, 3)(err)) : "";
                SafeRelease(ref err);
                throw new Exception(string.Format("D3DCompile {0} ({1}) failed: {2}", entry, target, msg));
            }
            SafeRelease(ref err);
            try
            {
                IntPtr ptr = GetVtbl<BlobGetPtrDel>(code, 3)(code);
                UIntPtr len = GetVtbl<BlobGetSizeDel>(code, 4)(code);
                IntPtr sh;
                if (createVtblIndex == 12) hr = GetVtbl<CreateVsDel>(_device, 12)(_device, ptr, len, IntPtr.Zero, out sh);
                else if (createVtblIndex == 15) hr = GetVtbl<CreatePsDel>(_device, 15)(_device, ptr, len, IntPtr.Zero, out sh);
                else hr = GetVtbl<CreateCsDel>(_device, 18)(_device, ptr, len, IntPtr.Zero, out sh);
                ThrowIfFailed(hr, "CreateShader(" + entry + ")");
                return sh;
            }
            finally { SafeRelease(ref code); }
        }

        // Ultra-low-power latency-bound pointer-chasing shader (~80-120 W @ high util)
        // Probes the absolute maximum SMU boost ceiling when power headroom is maximal.
        private const string ShaderUltraLight = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = (id.x * 131u + seed) & mask;
    float acc = 0.0f;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float4 v = buf[idx];
        acc += v.x;
        idx = ((uint)(abs(v.y) * 1048575.0f) + idx * 1664525u + 1013904223u) & mask;
    }
    buf[idx] = float4(acc * 0.001f, (float)(idx & 255u) * 0.0039f, 0.5f, 1.0f);
}";

        // Low-power-density shader (~145-165 W @ 80-88% util)
        private const string ShaderLight = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = (id.x + seed) & mask;
    float4 v = buf[idx];
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        uint nextIdx = ((idx * 1664525u + 1013904223u) ^ (i * 2654435761u)) & mask;
        float4 n = buf[nextIdx];
        v.x = v.x * 0.9991f + n.y * 0.0009f + 0.0001f;
        v.y = v.y * 0.9987f + n.z * 0.0013f;
        if (v.x > 10.0f) v.x *= 0.1f;
        idx = nextIdx;
    }
    buf[(id.x ^ seed) & mask] = v;
}";

        // Current-Shock + Critical-Path Shader:
        // Combines heavy VGPR pressure (16 float4 regs live), SFU transcendentals (sincos, exp2, log2, rsqrt),
        // divergent branching, and dense FMA to create maximum dI/dt current spike during peak boost!
        private const string ShaderShockSfu = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float4 r0 = buf[idx] + float4(0.11f, 0.22f, 0.33f, 0.44f);
    float4 r1 = float4(1.01f, 0.99f, 1.02f, 0.98f) + (float)(seed & 31u) * 0.001f;
    float4 r2 = float4(0.5f, 1.5f, 2.5f, 3.5f);
    float4 r3 = float4(0.7f, 0.3f, 0.9f, 0.1f);
    float4 r4 = r0 * r1 + r2;
    float4 r5 = r2 * r3 - r0;
    float4 r6 = r4 + r5;
    float4 r7 = r4 - r5;
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        float s, c;
        sincos(r0.x + (float)i * 0.13f, s, c);
        r0 = mad(r0, r1, float4(s, c, -s, -c) * 0.01f);
        r2 = rsqrt(abs(r0 * r0 + r3 * r3) + 0.001f);
        r4 = mad(r4, r2, exp2(frac(r5) * 0.5f));
        r5 = mad(r5, r6, log2(abs(r4) + 1.0f));
        if (((id.x + i) & 1u) != 0u)
            r6 = mad(r6, r7, r0 * 0.001f);
        else
            r7 = mad(r7, r6, -r2 * 0.001f);
        r3 = mad(r3, r1, (r6 - r7) * 0.0001f);
        r0 = frac(abs(r0)) + 0.1f;
        r4 = frac(abs(r4)) + 0.1f;
        r5 = frac(abs(r5)) + 0.1f;
    }
    buf[idx] = r0 + r2 + r3 + r4 + r5 + r6 + r7;
}";

        // Dense FMA power-limited baseline
        private const string ShaderHeavy = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<float4> buf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & mask;
    float4 a = float4(1.0001f, 0.9999f, 1.0002f, 0.9998f) + (float)(seed & 15u) * 0.0001f;
    float4 b = float4(0.9997f, 1.0003f, 0.9996f, 1.0004f);
    float4 c = float4(0.0001f, -0.0001f, 0.0002f, -0.0002f);
    float4 d = buf[idx];
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        d = mad(d, a, c); a = mad(a, b, d * 0.0001f);
        d = mad(d, b, -c); b = mad(b, a, d * 0.0001f);
        d = mad(d, a, c); d = mad(d, b, -c);
    }
    buf[idx] = d + a + b;
}";

        // Deterministic verification shader (accumulates XOR across dispatches so GPU never stalls on CPU readback!)
        // mode == 0: overwrite outBuf; mode == 1: XOR-accumulate into outBuf
        private const string ShaderVerify = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
RWStructuredBuffer<uint> outBuf : register(u0);
[numthreads(64, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ seed;
    uint h2 = (id.x * 2654435761u) ^ (seed * 374761393u);
    [loop]
    for (uint i = 0; i < iters; i++)
    {
        h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
        h = (h >> 22u) ^ h;
        h2 = ((h2 << 13u) ^ h2);
        h2 = ((h2 >> 17u) ^ h2);
        h2 = ((h2 << 5u) ^ h2) ^ h;
    }
    uint res = h ^ h2;
    if (mode == 0u) outBuf[id.x] = res;
    else outBuf[id.x] ^= res;
}";

        // Tuned Graphics Light: fewer taps (2-3) so power stays ~150-200W -> hits peak boost!
        private const string ShaderGfxLight = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vid : SV_VertexID)
{
    VSOut o;
    float2 p = float2((vid << 1) & 2, vid & 2);
    o.uv = p;
    o.pos = float4(p * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f), 0.0f, 1.0f);
    return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 uv = i.uv;
    float4 acc = 0;
    float off = (float)(seed & 255u) * 0.0039f;
    [loop]
    for (uint k = 0; k < iters; k++)
    {
        float2 tap = uv + float2(off + k * 0.0031f, k * 0.0023f);
        acc += tex0.Sample(samp0, tap) * (1.0f / (float)iters);
    }
    return acc;
}";

        // Tuned Graphics Particles: larger overlapping explosion quads to hit ~140-200W boost sweet spot
        private const string ShaderGfxParticles = @"
cbuffer Params : register(b0) { uint iters; uint seed; uint mask; uint mode; };
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float phase : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint qid = vid / 6u;
    uint cid = vid % 6u;
    uint h = (qid * 1664525u + seed * 1013904223u);
    float cx = ((float)(h & 1023u) / 511.5f) - 1.0f;
    float cy = ((float)((h >> 10) & 1023u) / 511.5f) - 1.0f;
    float sz = 0.18f + ((float)((h >> 20) & 255u) / 255.0f) * 0.40f;
    float2 corner;
    if (cid == 0u) corner = float2(-1, -1);
    else if (cid == 1u) corner = float2(1, -1);
    else if (cid == 2u) corner = float2(-1, 1);
    else if (cid == 3u) corner = float2(1, -1);
    else if (cid == 4u) corner = float2(1, 1);
    else corner = float2(-1, 1);
    VSOut o;
    o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, 0.0f, 1.0f);
    o.uv = corner * 0.5f + 0.5f;
    o.phase = (float)((h >> 8) & 255u) * 0.0245f;
    return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 d = i.uv - 0.5f;
    float r = sqrt(dot(d, d) + 0.0001f);
    float s, c;
    sincos(r * 12.0f + i.phase, s, c);
    float2 rotUv = float2(d.x * c - d.y * s, d.x * s + d.y * c) + 0.5f;
    float4 t = tex0.Sample(samp0, rotUv);
    float falloff = saturate(1.0f - r * 2.0f);
    return float4(t.rgb * falloff, falloff * 0.15f);
}";

        public enum WorkKind { CsUltraLight, CsLight, CsShockSfu, CsHeavy, GfxLight, GfxParticles }

        public int CheckDeviceRemoved() { return GetVtbl<GetDeviceRemovedReasonDel>(_device, 37)(_device); }

        private void UpdateCB(uint iters, uint seed, uint mask, uint mode)
        {
            uint[] cbData = { iters, seed, mask, mode };
            GCHandle h = GCHandle.Alloc(cbData, GCHandleType.Pinned);
            try { GetVtbl<UpdateSubresourceDel>(_context, 48)(_context, _cbuffer, 0, IntPtr.Zero, h.AddrOfPinnedObject(), 0, 0); }
            finally { h.Free(); }
        }

        private double FlushAndWaitMs(out int tdrHr)
        {
            tdrHr = 0;
            var sw = Stopwatch.StartNew();
            GetVtbl<EndDel>(_context, 28)(_context, _eventQuery);
            GetVtbl<FlushDel>(_context, 111)(_context);

            var getData = GetVtbl<GetDataDel>(_context, 29);
            int done = 0;
            GCHandle hd = GCHandle.Alloc(done, GCHandleType.Pinned);
            try
            {
                while (true)
                {
                    int hr = getData(_context, _eventQuery, hd.AddrOfPinnedObject(), 4, 0);
                    if (hr == 0) break;
                    if (hr < 0)
                    {
                        tdrHr = CheckDeviceRemoved();
                        if (tdrHr == 0) tdrHr = hr;
                        break;
                    }
                    if (sw.ElapsedMilliseconds > 5000)
                    {
                        tdrHr = CheckDeviceRemoved();
                        if (tdrHr == 0) tdrHr = DXGI_ERROR_DEVICE_HUNG;
                        break;
                    }
                    Thread.SpinWait(200);
                }
            }
            finally { hd.Free(); }
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        public double RunStepMs(WorkKind kind, uint countOrGroups, uint iters, uint seed, out int tdrHr)
        {
            UpdateCB(iters, seed, (uint)(BufferElements - 1), (uint)kind);
            var sw = Stopwatch.StartNew();

            if (kind == WorkKind.GfxLight || kind == WorkKind.GfxParticles)
            {
                var vp = new D3D11_VIEWPORT { Width = RenderW, Height = RenderH, MinDepth = 0, MaxDepth = 1 };
                GetVtbl<RSSetViewportsDel>(_context, 44)(_context, 1, new[] { vp });
                GetVtbl<OMSetRtvsDel>(_context, 33)(_context, 1, new[] { _rtv }, IntPtr.Zero);
                GetVtbl<IASetTopologyDel>(_context, 24)(_context, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                GetVtbl<SetCBsDel>(_context, 7)(_context, 0, 1, new[] { _cbuffer });
                GetVtbl<SetCBsDel>(_context, 16)(_context, 0, 1, new[] { _cbuffer });
                GetVtbl<PSSetSrvsDel>(_context, 8)(_context, 0, 1, new[] { _srcSrv });
                GetVtbl<PSSetSamplersDel>(_context, 10)(_context, 0, 1, new[] { _sampler });

                if (kind == WorkKind.GfxLight)
                {
                    GetVtbl<OMSetBlendDel>(_context, 35)(_context, IntPtr.Zero, null, 0xFFFFFFFF);
                    GetVtbl<SetShaderDel>(_context, 11)(_context, _vsFullscreen, IntPtr.Zero, 0);
                    GetVtbl<SetShaderDel>(_context, 9)(_context, _psLightGfx, IntPtr.Zero, 0);
                    for (uint p = 0; p < countOrGroups; p++)
                        GetVtbl<DrawDel>(_context, 13)(_context, 3, 0);
                }
                else
                {
                    GetVtbl<OMSetBlendDel>(_context, 35)(_context, _blendAdditive, new[] { 1f, 1f, 1f, 1f }, 0xFFFFFFFF);
                    GetVtbl<SetShaderDel>(_context, 11)(_context, _vsParticles, IntPtr.Zero, 0);
                    GetVtbl<SetShaderDel>(_context, 9)(_context, _psParticles, IntPtr.Zero, 0);
                    GetVtbl<DrawDel>(_context, 13)(_context, countOrGroups * 6u, 0);
                }
            }
            else
            {
                IntPtr cs = kind == WorkKind.CsUltraLight ? _csUltraLight
                          : kind == WorkKind.CsLight ? _csLight
                          : kind == WorkKind.CsShockSfu ? _csShockSfu : _csHeavy;
                GetVtbl<SetShaderDel>(_context, 69)(_context, cs, IntPtr.Zero, 0);
                GetVtbl<SetCBsDel>(_context, 71)(_context, 0, 1, new[] { _cbuffer });
                GetVtbl<CSSetUavDel>(_context, 68)(_context, 0, 1, new[] { _uav }, IntPtr.Zero);
                GetVtbl<DispatchDel>(_context, 41)(_context, countOrGroups, 1, 1);
            }

            FlushAndWaitMs(out tdrHr);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        // Fires a zero-gap Back-to-Back Shock: submits Heavy SFU+VGPR Compute Shock AND Fullscreen Gfx in ONE flush!
        // Maximizes dI/dt current transient (150W -> 310W+) while SMU clock is still at peak 3300+ MHz.
        public double RunBackToBackShockMs(uint shockGroups, uint shockIters, uint gfxPasses, uint seed, out int tdrHr)
        {
            var sw = Stopwatch.StartNew();

            // 1) Queue Heavy SFU+VGPR Compute Shock
            UpdateCB(shockIters, seed, (uint)(BufferElements - 1), 0);
            GetVtbl<SetShaderDel>(_context, 69)(_context, _csShockSfu, IntPtr.Zero, 0);
            GetVtbl<SetCBsDel>(_context, 71)(_context, 0, 1, new[] { _cbuffer });
            GetVtbl<CSSetUavDel>(_context, 68)(_context, 0, 1, new[] { _uav }, IntPtr.Zero);
            GetVtbl<DispatchDel>(_context, 41)(_context, shockGroups, 1, 1);

            // 2) Immediately queue Heavy 12-tap Fullscreen Graphics pass on same flush (hits TMUs+ROPs -> 310W+!)
            UpdateCB(12, seed, (uint)(BufferElements - 1), 0);
            var vp = new D3D11_VIEWPORT { Width = RenderW, Height = RenderH, MinDepth = 0, MaxDepth = 1 };
            GetVtbl<RSSetViewportsDel>(_context, 44)(_context, 1, new[] { vp });
            GetVtbl<OMSetRtvsDel>(_context, 33)(_context, 1, new[] { _rtv }, IntPtr.Zero);
            GetVtbl<IASetTopologyDel>(_context, 24)(_context, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            GetVtbl<OMSetBlendDel>(_context, 35)(_context, IntPtr.Zero, null, 0xFFFFFFFF);
            GetVtbl<SetCBsDel>(_context, 7)(_context, 0, 1, new[] { _cbuffer });
            GetVtbl<SetCBsDel>(_context, 16)(_context, 0, 1, new[] { _cbuffer });
            GetVtbl<PSSetSrvsDel>(_context, 8)(_context, 0, 1, new[] { _srcSrv });
            GetVtbl<PSSetSamplersDel>(_context, 10)(_context, 0, 1, new[] { _sampler });
            GetVtbl<SetShaderDel>(_context, 11)(_context, _vsFullscreen, IntPtr.Zero, 0);
            GetVtbl<SetShaderDel>(_context, 9)(_context, _psLightGfx, IntPtr.Zero, 0);
            for (uint p = 0; p < gfxPasses; p++)
                GetVtbl<DrawDel>(_context, 13)(_context, 3, 0);

            FlushAndWaitMs(out tdrHr);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        public void QueueVerifyDispatch(uint seed, uint iters, bool accumulate)
        {
            UpdateCB(iters, seed, 0, accumulate ? 1u : 0u);
            GetVtbl<SetShaderDel>(_context, 69)(_context, _csVerify, IntPtr.Zero, 0);
            GetVtbl<SetCBsDel>(_context, 71)(_context, 0, 1, new[] { _cbuffer });
            GetVtbl<CSSetUavDel>(_context, 68)(_context, 0, 1, new[] { _verifyUav }, IntPtr.Zero);
            GetVtbl<DispatchDel>(_context, 41)(_context, VerifyElements / 64, 1, 1);
        }

        public int ReadbackAndCompareAccumulated(List<uint> seeds, uint iters, out int tdrHr)
        {
            GetVtbl<CopyResourceDel>(_context, 47)(_context, _verifyStaging, _verifyBuf);
            FlushAndWaitMs(out tdrHr);
            if (tdrHr != 0) return -1;

            D3D11_MAPPED_SUBRESOURCE mapped;
            if (GetVtbl<MapDel>(_context, 14)(_context, _verifyStaging, 0, D3D11_MAP_READ, 0, out mapped) < 0) return -1;

            int mismatches = 0;
            try
            {
                for (uint i = 0; i < VerifyElements; i++)
                {
                    uint gpuVal = (uint)Marshal.ReadInt32(mapped.pData, (int)(i * 4));
                    uint expected = 0;
                    for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                    {
                        uint seed = seeds[sIdx];
                        uint h = unchecked((i * 747796405u + 2891336453u) ^ seed);
                        uint h2 = unchecked((i * 2654435761u) ^ (seed * 374761393u));
                        for (uint k = 0; k < iters; k++)
                        {
                            h = unchecked(((h >> (int)((h >> 28) + 4u)) ^ h) * 277803737u);
                            h = (h >> 22) ^ h;
                            h2 = (h2 << 13) ^ h2;
                            h2 = (h2 >> 17) ^ h2;
                            h2 = ((h2 << 5) ^ h2) ^ h;
                        }
                        expected ^= (h ^ h2);
                    }
                    if (gpuVal != expected) mismatches++;
                }
            }
            finally { GetVtbl<UnmapDel>(_context, 15)(_context, _verifyStaging, 0); }
            return mismatches;
        }

        public int RunIntegrityCheck(uint seed, uint iters, out int tdrHr)
        {
            QueueVerifyDispatch(seed, iters, false);
            return ReadbackAndCompareAccumulated(new List<uint> { seed }, iters, out tdrHr);
        }

        public void Dispose()
        {
            SafeRelease(ref _psParticles); SafeRelease(ref _vsParticles);
            SafeRelease(ref _psLightGfx);  SafeRelease(ref _vsFullscreen);
            SafeRelease(ref _csVerify);    SafeRelease(ref _csHeavy);
            SafeRelease(ref _csShockSfu);  SafeRelease(ref _csLight);
            SafeRelease(ref _csUltraLight);
            SafeRelease(ref _eventQuery);  SafeRelease(ref _blendAdditive);
            SafeRelease(ref _sampler);     SafeRelease(ref _srcSrv);
            SafeRelease(ref _srcTex);      SafeRelease(ref _rtv);
            SafeRelease(ref _rtTex);       SafeRelease(ref _cbuffer);
            SafeRelease(ref _verifyStaging); SafeRelease(ref _verifyUav); SafeRelease(ref _verifyBuf);
            SafeRelease(ref _uav);         SafeRelease(ref _buffer);
            SafeRelease(ref _context);     SafeRelease(ref _device);
        }
    }

    // =========================================================================
    // Benchmark Orchestrator (v3)
    // =========================================================================
    public static class Program
    {
        private class PhaseStats
        {
            public string Name;
            public int SampleCount, PeakGfxClk, Peak250msGfxClk, PeakPowerW, PeakVoltageMv, PeakHotspotC;
            public int MinVoltageUnderLoadMv = 9999;
            public double SumGfxClk, SumPowerW, SumGpuUtil;
            public int SamplesOver3200, SamplesOver3300, SamplesOver3400;
            public int IntegrityErrors;
        }

        private static readonly object SampleLock = new object();
        private static readonly List<AdlTelemetry.Sample> AllSamples = new List<AdlTelemetry.Sample>();
        private static volatile string CurrentPhase = "Idle";
        private static volatile bool StopTelemetry = false;
        private static volatile bool SafeStopTriggered = false;
        private static int SafeStopMHz = 0;

        public static int Run(string[] args) { return Main(args); }

        static int Main(string[] args)
        {
            int phaseDurationSec = 8;
            string csvPath = null;
            string mode = "all";

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--duration" || a == "-d") && i + 1 < args.Length) int.TryParse(args[++i], out phaseDurationSec);
                else if (a == "--quick") phaseDurationSec = 5;
                else if (a == "--soak") phaseDurationSec = 30;
                else if (a == "--safe-stop" && i + 1 < args.Length) int.TryParse(args[++i], out SafeStopMHz);
                else if (a == "--csv" && i + 1 < args.Length) csvPath = args[++i];
                else if (a == "--mode" && i + 1 < args.Length) mode = args[++i].ToLowerInvariant();
                else if (a == "--help" || a == "-h") { PrintHelp(); return 0; }
            }

            if (string.IsNullOrEmpty(csvPath))
                csvPath = Path.Combine(Environment.CurrentDirectory,
                    string.Format("boost_spike_log_{0:yyyyMMdd_HHmmss}.csv", DateTime.Now));

            Console.WriteLine("=======================================================================================");
            Console.WriteLine("  AMD RDNA Boost-Ceiling & Vdroop-Shock Instability Catcher (v3)");
            Console.WriteLine("  Hunts peak SMU boost ceiling, dI/dt Vdroop shocks, silent bitflips & TDR (0x141)");
            Console.WriteLine("=======================================================================================");

            using (var adl = new AdlTelemetry())
            using (var gpu = new D3D11BenchEngine())
            using (var csvWriter = new StreamWriter(csvPath, false, Encoding.UTF8))
            {
                csvWriter.WriteLine("TimeSec,Phase,GfxClkMHz,MemClkMHz,GfxActivityPct,MemActivityPct,VoltageMv,BoardPowerW,EdgeTempC,HotspotTempC,MemTempC,FanRpm");
                csvWriter.Flush();

                Console.WriteLine("GPU (ADL2)     : " + (adl.Available ? adl.AdapterName : "ADL2 unavailable"));
                Console.WriteLine("Phase duration : " + phaseDurationSec + "s per phase (mode=" + mode + ")");
                if (SafeStopMHz > 0) Console.WriteLine("Safe-stop cap  : " + SafeStopMHz + " MHz");
                Console.WriteLine("CSV log (live) : " + csvPath);
                Console.WriteLine();

                var globalSw = Stopwatch.StartNew();
                int flushCounter = 0;
                var telemetryThread = new Thread(() =>
                {
                    while (!StopTelemetry)
                    {
                        AdlTelemetry.Sample s;
                        if (adl.TryRead(globalSw.Elapsed.TotalSeconds, CurrentPhase, out s))
                        {
                            lock (SampleLock)
                            {
                                AllSamples.Add(s);
                                csvWriter.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                    "{0:F3},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11}",
                                    s.TimeSec, s.Phase, s.GfxClkMHz, s.MemClkMHz, s.GfxActivityPct, s.MemActivityPct,
                                    s.VoltageMv, s.BoardPowerW, s.EdgeTempC, s.HotspotTempC, s.MemTempC, s.FanRpm));
                                if (++flushCounter >= 10) { csvWriter.Flush(); flushCounter = 0; }
                            }
                            if (SafeStopMHz > 0 && s.GfxClkMHz >= SafeStopMHz) SafeStopTriggered = true;
                        }
                        Thread.Sleep(50);
                    }
                    lock (SampleLock) { csvWriter.Flush(); }
                }) { IsBackground = true };
                telemetryThread.Start();

                var phaseOrder = new List<string>();
                var phaseErrors = new Dictionary<string, int>();
                int tdrHr = 0;
                uint verifySeed = 0x55AA1234u;

                try
                {
                    CurrentPhase = "Warmup";
                    RunSteadyPhase(gpu, D3D11BenchEngine.WorkKind.CsLight, 1.5, 4096, 8, 1.0, ref tdrHr);

                    if (mode == "all" || mode == "ceiling")
                    {
                        // 1) Narrow low-CU-occupancy dispatch (~80-120 W) to probe absolute max SMU boost ceiling
                        RunAndRecord(gpu, phaseOrder, phaseErrors, "Ceiling-Narrow",     D3D11BenchEngine.WorkKind.CsUltraLight, phaseDurationSec, 256, 64, 0.95, ref tdrHr, ref verifySeed);
                        // 2) Light compute sweet spot (~150-165 W)
                        RunAndRecord(gpu, phaseOrder, phaseErrors, "Ceiling-CS-Light",   D3D11BenchEngine.WorkKind.CsLight,      phaseDurationSec, 4096, 12, 0.88, ref tdrHr, ref verifySeed);
                    }

                    if (mode == "all" || mode == "graphics")
                    {
                        // 3) Tuned Graphics Light (1 tap @ 2560x1440 -> ~150-185 W boost sweet spot!)
                        RunAndRecord(gpu, phaseOrder, phaseErrors, "Gfx-SweetSpot",      D3D11BenchEngine.WorkKind.GfxLight,     phaseDurationSec, 3, 1, 0.92, ref tdrHr, ref verifySeed);
                    }

                    if (mode == "all" || mode == "shock")
                    {
                        // 5) Vdroop-Shock: Hold Peak-Boost (3300+ MHz) -> ZERO-GAP sudden SFU+VGPR+Explosion Current Shock!
                        RunCustomPhase(gpu, phaseOrder, phaseErrors, "Vdroop-Shock", phaseDurationSec,
                            (ref int hr, ref uint seed, ref int errs) => RunVdroopShockPhase(gpu, phaseDurationSec, ref hr, ref seed, ref errs),
                            ref tdrHr, ref verifySeed);
                    }

                    if (mode == "all" || mode == "critical")
                    {
                        // 6) Sustained High-Frequency Critical-Path + Continuous Integrity Verification
                        RunCustomPhase(gpu, phaseOrder, phaseErrors, "HighFreq-CritPath", phaseDurationSec,
                            (ref int hr, ref uint seed, ref int errs) => RunCriticalPathPhase(gpu, phaseDurationSec, ref hr, ref seed, ref errs),
                            ref tdrHr, ref verifySeed);
                    }

                    if (mode == "all" || mode == "heavy")
                    {
                        // 7) Heavy power-limited baseline for direct contrast
                        RunAndRecord(gpu, phaseOrder, phaseErrors, "Heavy-FMA-100%",     D3D11BenchEngine.WorkKind.CsHeavy,      phaseDurationSec, 16384, 64, 1.00, ref tdrHr, ref verifySeed);
                    }
                }
                finally
                {
                    StopTelemetry = true;
                    telemetryThread.Join(1000);
                }

                PrintSummary(phaseOrder, phaseErrors, tdrHr);
                int totalErr = 0;
                foreach (var kv in phaseErrors) totalErr += kv.Value;
                return tdrHr != 0 ? 2 : (totalErr > 0 ? 3 : 0);
            }
        }

        private delegate void CustomPhaseAction(ref int tdrHr, ref uint verifySeed, ref int errs);

        private static void RunCustomPhase(
            D3D11BenchEngine gpu, List<string> order, Dictionary<string, int> phaseErrors,
            string name, double sec, CustomPhaseAction action, ref int tdrHr, ref uint verifySeed)
        {
            if (tdrHr != 0 || SafeStopTriggered) return;
            order.Add(name);
            CurrentPhase = name;
            Console.Write(string.Format("Running {0,-19} ({1}s)... ", name, sec));
            int errs = 0;
            action(ref tdrHr, ref verifySeed, ref errs);
            phaseErrors[name] = errs;
            Console.WriteLine(tdrHr != 0 ? string.Format("TDR! 0x{0:X8}", tdrHr)
                            : (errs > 0 ? string.Format("CORRUPTION! ({0} errs)", errs)
                            : (SafeStopTriggered ? "SAFE-STOP" : "OK")));
        }

        private static void RunAndRecord(
            D3D11BenchEngine gpu, List<string> order, Dictionary<string, int> phaseErrors, string name,
            D3D11BenchEngine.WorkKind kind, double sec, uint countOrGroups, uint iters, double duty,
            ref int tdrHr, ref uint verifySeed)
        {
            if (tdrHr != 0 || SafeStopTriggered) return;
            order.Add(name);
            CurrentPhase = name;
            Console.Write(string.Format("Running {0,-19} ({1}s)... ", name, sec));
            RunSteadyPhase(gpu, kind, sec, countOrGroups, iters, duty, ref tdrHr);
            int errs = 0;
            if (tdrHr == 0 && !SafeStopTriggered)
            {
                int e = gpu.RunIntegrityCheck(verifySeed++, 48, out tdrHr);
                if (e > 0) errs += e;
            }
            phaseErrors[name] = errs;
            Console.WriteLine(tdrHr != 0 ? string.Format("TDR! 0x{0:X8}", tdrHr)
                            : (errs > 0 ? string.Format("CORRUPTION! ({0} errs)", errs)
                            : (SafeStopTriggered ? "SAFE-STOP" : "OK")));
        }

        private static void RunSteadyPhase(
            D3D11BenchEngine gpu, D3D11BenchEngine.WorkKind kind,
            double durationSec, uint countOrGroups, uint iters, double targetDuty, ref int tdrHr)
        {
            var sw = Stopwatch.StartNew();
            uint seed = 1;
            while (sw.Elapsed.TotalSeconds < durationSec && tdrHr == 0 && !SafeStopTriggered)
            {
                double gpuMs = gpu.RunStepMs(kind, countOrGroups, iters, seed++, out tdrHr);
                if (tdrHr != 0) break;
                if (targetDuty < 0.995 && gpuMs > 0.05)
                {
                    double sleepMs = gpuMs * ((1.0 - targetDuty) / targetDuty);
                    if (sleepMs > 0.2) PreciseWaitMs(sleepMs);
                }
            }
        }

        // THE KILLER PHASE:
        // 1. Hold GPU in Peak-Boost state (CsLight @ ~155W -> 3300+ MHz) for 250 ms
        // 2. ZERO GAP: Fire sudden SFU+VGPR + 12-tap 2560x1440 Fullscreen Shock (~310W+!)
        //    to cause maximum dI/dt Vdroop while clock is STILL at peak boost!
        // 3. Accumulate GPU integrity hash without CPU stall; verify at end of phase!
        private static void RunVdroopShockPhase(
            D3D11BenchEngine gpu, double durationSec, ref int tdrHr, ref uint verifySeed, ref int errs)
        {
            var sw = Stopwatch.StartNew();
            uint seed = 9000;
            uint[] shockItersTable = { 24, 48, 80, 120 };
            var verifySeeds = new List<uint>();
            int idx = 0;

            while (sw.Elapsed.TotalSeconds < durationSec && tdrHr == 0 && !SafeStopTriggered)
            {
                // Step 1: Climb to max boost (~260 ms of light compute)
                var climbSw = Stopwatch.StartNew();
                while (climbSw.ElapsedMilliseconds < 260 && sw.Elapsed.TotalSeconds < durationSec && tdrHr == 0 && !SafeStopTriggered)
                {
                    double ms = gpu.RunStepMs(D3D11BenchEngine.WorkKind.CsLight, 4096, 12, seed++, out tdrHr);
                    if (tdrHr != 0) return;
                    if (ms > 0.1) PreciseWaitMs(ms * 0.14);
                }
                if (sw.Elapsed.TotalSeconds >= durationSec || tdrHr != 0 || SafeStopTriggered) break;

                // Step 2: ZERO-GAP Current Shock (Compute SFU+VGPR + Heavy Fullscreen Graphics in ONE flush -> 300W+!)
                uint sIters = shockItersTable[idx++ % shockItersTable.Length];
                gpu.RunBackToBackShockMs(16384, sIters, 4, seed++, out tdrHr);
                if (tdrHr != 0) return;

                // Step 3: Accumulate deterministic hash on GPU (ZERO CPU readback stall!)
                uint vs = verifySeed++;
                gpu.QueueVerifyDispatch(vs, 32, verifySeeds.Count > 0);
                verifySeeds.Add(vs);
            }

            if (tdrHr == 0 && verifySeeds.Count > 0)
            {
                int e = gpu.ReadbackAndCompareAccumulated(verifySeeds, 32, out tdrHr);
                if (e > 0) errs += e;
            }
        }

        // Sustained High-Frequency Critical-Path + Continuous GPU-Accumulated Integrity Verification
        // Zero CPU stalls: keeps GPU pinned at ~85-92% util & ~3280-3310 MHz while hashing every step!
        private static void RunCriticalPathPhase(
            D3D11BenchEngine gpu, double durationSec, ref int tdrHr, ref uint verifySeed, ref int errs)
        {
            var sw = Stopwatch.StartNew();
            uint seed = 20000;
            var verifySeeds = new List<uint>();
            while (sw.Elapsed.TotalSeconds < durationSec && tdrHr == 0 && !SafeStopTriggered)
            {
                double ms1 = gpu.RunStepMs(D3D11BenchEngine.WorkKind.CsLight, 4096, 12, seed++, out tdrHr);
                if (tdrHr != 0) return;
                double ms2 = gpu.RunStepMs(D3D11BenchEngine.WorkKind.CsShockSfu, 2048, 16, seed++, out tdrHr);
                if (tdrHr != 0) return;
                uint vs = verifySeed++;
                gpu.QueueVerifyDispatch(vs, 48, verifySeeds.Count > 0);
                verifySeeds.Add(vs);
                double total = ms1 + ms2;
                if (total > 0.1) PreciseWaitMs(total * 0.15);
            }

            if (tdrHr == 0 && verifySeeds.Count > 0)
            {
                int e = gpu.ReadbackAndCompareAccumulated(verifySeeds, 48, out tdrHr);
                if (e > 0) errs += e;
            }
        }

        private static void PreciseWaitMs(double ms)
        {
            if (ms >= 2.0) { Thread.Sleep((int)(ms - 1.0)); ms = 1.0; }
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalMilliseconds < ms) Thread.SpinWait(50);
        }

        private static void PrintSummary(List<string> phaseOrder, Dictionary<string, int> phaseErrors, int tdrHr)
        {
            List<AdlTelemetry.Sample> snap;
            lock (SampleLock) { snap = new List<AdlTelemetry.Sample>(AllSamples); }

            Console.WriteLine();
            Console.WriteLine("=================================================================================================================");
            Console.WriteLine(string.Format("{0,-18} | {1,6} | {2,7} | {3,6} | {4,5} | {5,6} | {6,6} | {7,9} | {8,5} | {9,13}",
                "Phase", "Peak", "250msPk", "AvgClk", "Util%", "AvgPwr", "PkPwr", "Min-Pk mV", "HotC", ">=3200/3300"));
            Console.WriteLine("-----------------------------------------------------------------------------------------------------------------");

            int globalPeak = 0, globalPeak250 = 0;
            int totalOver3200 = 0, totalOver3300 = 0, totalOver3400 = 0;
            int totalErrs = 0;

            foreach (string p in phaseOrder)
            {
                var ps = snap.FindAll(x => x.Phase == p);
                if (ps.Count == 0) continue;

                var st = new PhaseStats { Name = p, SampleCount = ps.Count };
                phaseErrors.TryGetValue(p, out st.IntegrityErrors);
                totalErrs += st.IntegrityErrors;

                for (int i = 0; i < ps.Count; i++)
                {
                    var s = ps[i];
                    if (s.GfxClkMHz > st.PeakGfxClk) st.PeakGfxClk = s.GfxClkMHz;
                    if (s.BoardPowerW > st.PeakPowerW) st.PeakPowerW = s.BoardPowerW;
                    if (s.VoltageMv > st.PeakVoltageMv) st.PeakVoltageMv = s.VoltageMv;
                    if (s.GfxActivityPct >= 50 && s.VoltageMv > 0 && s.VoltageMv < st.MinVoltageUnderLoadMv)
                        st.MinVoltageUnderLoadMv = s.VoltageMv;
                    if (s.HotspotTempC > st.PeakHotspotC) st.PeakHotspotC = s.HotspotTempC;
                    st.SumGfxClk += s.GfxClkMHz;
                    st.SumPowerW += s.BoardPowerW;
                    st.SumGpuUtil += s.GfxActivityPct;
                    if (s.GfxClkMHz >= 3200) st.SamplesOver3200++;
                    if (s.GfxClkMHz >= 3300) st.SamplesOver3300++;
                    if (s.GfxClkMHz >= 3400) st.SamplesOver3400++;

                    if (i >= 4)
                    {
                        int avg250 = (ps[i].GfxClkMHz + ps[i - 1].GfxClkMHz + ps[i - 2].GfxClkMHz + ps[i - 3].GfxClkMHz + ps[i - 4].GfxClkMHz) / 5;
                        if (avg250 > st.Peak250msGfxClk) st.Peak250msGfxClk = avg250;
                    }
                }
                if (st.Peak250msGfxClk == 0) st.Peak250msGfxClk = st.PeakGfxClk;
                if (st.MinVoltageUnderLoadMv == 9999) st.MinVoltageUnderLoadMv = st.PeakVoltageMv;

                if (st.PeakGfxClk > globalPeak) globalPeak = st.PeakGfxClk;
                if (st.Peak250msGfxClk > globalPeak250) globalPeak250 = st.Peak250msGfxClk;
                totalOver3200 += st.SamplesOver3200;
                totalOver3300 += st.SamplesOver3300;
                totalOver3400 += st.SamplesOver3400;

                string vRange = string.Format("{0,4}-{1,-4}", st.MinVoltageUnderLoadMv, st.PeakVoltageMv);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-18} | {1,6} | {2,7} | {3,6:F0} | {4,4:F0}% | {5,5:F0}W | {6,5}W | {7,9} | {8,4}C | {9,3}/{10,-3} ({11}ms)",
                    st.Name, st.PeakGfxClk, st.Peak250msGfxClk, st.SumGfxClk / st.SampleCount,
                    st.SumGpuUtil / st.SampleCount, st.SumPowerW / st.SampleCount, st.PeakPowerW,
                    vRange, st.PeakHotspotC, st.SamplesOver3200, st.SamplesOver3300, st.SamplesOver3300 * 50));
            }

            Console.WriteLine("=================================================================================================================");
            Console.WriteLine(string.Format("Overall Instant Peak GFXCLK    : {0} MHz", globalPeak));
            Console.WriteLine(string.Format("Overall 250ms Sustained Peak   : {0} MHz", globalPeak250));
            Console.WriteLine(string.Format("Samples >= 3200 / 3300 / 3400  : {0} / {1} / {2} (50ms each)", totalOver3200, totalOver3300, totalOver3400));
            Console.WriteLine(string.Format("GPU Math Integrity Errors      : {0}", totalErrs));

            if (tdrHr != 0)
                Console.WriteLine(string.Format("RESULT: DRIVER TIMEOUT / DEVICE REMOVED CAUGHT! HRESULT=0x{0:X8}", tdrHr));
            else if (totalErrs > 0)
                Console.WriteLine("RESULT: SILENT GPU DATA CORRUPTION CAUGHT! (Timing violation under boost/Vdroop without full TDR)");
            else if (SafeStopTriggered)
                Console.WriteLine("RESULT: Stopped early by --safe-stop threshold (no crash).");
            else if (globalPeak >= 3300)
                Console.WriteLine("RESULT: STABLE in this run (no TDR, 0 bitflips), peak boost reached >= 3300 MHz.");
            else
                Console.WriteLine("RESULT: STABLE in this run (no TDR, 0 bitflips), clocks stayed below 3300 MHz.");
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: run.ps1 [options]  (or GpuBoostSpikeBench.exe [options])");
            Console.WriteLine("  --duration <sec>   Seconds per phase (default: 8)");
            Console.WriteLine("  --quick            5 seconds per phase");
            Console.WriteLine("  --soak             30 seconds per phase");
            Console.WriteLine("  --mode <name>      all | ceiling | graphics | shock | critical | heavy");
            Console.WriteLine("  --safe-stop <MHz>  Stop early if GFXCLK reaches threshold");
            Console.WriteLine("  --csv <path>       Output CSV path");
        }
    }
}

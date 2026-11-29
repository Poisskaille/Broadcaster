using System;
using System.Runtime.InteropServices;
using SharpDX.MediaFoundation;

namespace Broadcaster
{
    // Read-only access to the actual attributes published by the UVC/Media Foundation
    // driver. SharpDX does not expose every MF_MT_* key with the same name on all
    // versions, so read the documented IMFAttributes::GetUINT32 slot directly.
    internal static class NativeVideoMetadata
    {
        internal static readonly Guid Matrix = new Guid("3E23D450-2C75-4D25-A00E-B91670D12327");
        internal static readonly Guid Range = new Guid("C21B8EE5-B956-4071-8DAF-325EDF5CAB11");
        internal static readonly Guid ChromaSiting = new Guid("65DF2370-C773-4C33-AA64-843E068EFB0C");
        internal static readonly Guid Stride = new Guid("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        private static readonly Guid AttributesIid = new Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3");
        private static readonly Guid Buffer2DIid = new Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB");

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetUInt32Callback(IntPtr self, ref Guid key, out uint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetBufferLengthCallback(IntPtr self, out int length);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CopyBufferCallback(IntPtr self, IntPtr destination, int capacity);

        private static T GetMethod<T>(IntPtr iface, int index) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(iface);
            IntPtr method = Marshal.ReadIntPtr(vtable, checked(index * IntPtr.Size));
            return (T)(object)Marshal.GetDelegateForFunctionPointer(method, typeof(T));
        }

        public static bool TryGetUInt32(MediaType mediaType, Guid key, out uint value)
        {
            value = 0;
            if (mediaType == null) return false;
            IntPtr iface = IntPtr.Zero;
            try
            {
                Guid iid = AttributesIid;
                if (Marshal.QueryInterface(mediaType.NativePointer, ref iid, out iface) < 0 || iface == IntPtr.Zero)
                    return false;
                // IUnknown: 0..2; IMFAttributes: GetItem, GetItemType, CompareItem,
                // Compare, GetUINT32 = slot 7.
                var method = GetMethod<GetUInt32Callback>(iface, 7);
                return method(iface, ref key, out value) >= 0;
            }
            catch (Exception) { return false; }
            finally { if (iface != IntPtr.Zero) Marshal.Release(iface); }
        }

        // For padded IMF2DBuffer samples: the native interface can produce a
        // tightly packed copy with the correct row layout, avoiding guessing pitch
        // from the total byte length. It is only called on the slow-path.
        public static bool TryCopyContiguous(MediaBuffer buffer, byte[] destination)
        {
            if (buffer == null || destination == null) return false;
            IntPtr iface = IntPtr.Zero;
            GCHandle pin = default(GCHandle);
            try
            {
                Guid iid = Buffer2DIid;
                if (Marshal.QueryInterface(buffer.NativePointer, ref iid, out iface) < 0 || iface == IntPtr.Zero)
                    return false;
                // IMF2DBuffer: Lock2D=3, Unlock2D=4, GetScanline0AndPitch=5,
                // IsContiguousFormat=6, GetContiguousLength=7, ContiguousCopyTo=8.
                int size;
                if (GetMethod<GetBufferLengthCallback>(iface, 7)(iface, out size) < 0 || size != destination.Length)
                    return false;
                pin = GCHandle.Alloc(destination, GCHandleType.Pinned);
                return GetMethod<CopyBufferCallback>(iface, 8)(iface, pin.AddrOfPinnedObject(), destination.Length) >= 0;
            }
            catch (Exception) { return false; }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                if (iface != IntPtr.Zero) Marshal.Release(iface);
            }
        }
    }
}

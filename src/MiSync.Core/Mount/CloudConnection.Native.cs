using System.Runtime.InteropServices;

namespace MiSync.Core.Mount;

public sealed partial class CloudConnection
{
    // Layouts from Windows SDK um/cfapi.h. Only the TRANSFER_DATA union arm is passed to CfExecute.
    private static unsafe class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct RootInfo
        {
            public long FileId;
            public uint Hydration, Population, InSync, HardLink, Status;
            public fixed char ProviderName[256];
            public fixed char Version[256];
            public uint IdentityLength;
            public fixed byte Identity[1];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Callback
        {
            public int Type;
            public delegate* unmanaged[Stdcall]<Info*, Parameters*, void> Function;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Info
        {
            public uint Size;
            public long Connection;
            public nint Context;
            public nint VolumeGuid, VolumeDosName;
            public uint Serial;
            public long RootId;
            public nint RootIdentity;
            public uint RootIdentityLength;
            public long FileId, FileSize;
            public byte* FileIdentity;
            public uint FileIdentityLength;
            public nint Path;
            public long Transfer;
            public byte Priority;
            public nint CorrelationVector, Process;
            public long Request;
        }

        // CF_CALLBACK_PARAMETERS.FetchData and .Cancel.FetchData have a common range prefix.
        [StructLayout(LayoutKind.Sequential)]
        internal struct Parameters
        {
            public uint Size, Padding, Flags;
            public long Offset, Length;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Operation
        {
            public uint Size, Type;
            public long Connection, Transfer;
            public nint CorrelationVector, SyncStatus;
            public long Request;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TransferData
        {
            public uint Size, Padding, Flags;
            public int Status;
            public byte* Buffer;
            public long Offset, Length;
        }

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int CfGetSyncRootInfoByPath(string path, int infoClass, byte* info, uint length, out uint bytes);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int CfConnectSyncRoot(string path, Callback* callbacks, nint context, uint flags, out long connection);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        internal static extern int CfDisconnectSyncRoot(long connection);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        internal static extern int CfExecute(Operation* operation, TransferData* data);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        internal static extern int CfReportProviderProgress(long connection, long transfer, long total, long completed);
    }
}

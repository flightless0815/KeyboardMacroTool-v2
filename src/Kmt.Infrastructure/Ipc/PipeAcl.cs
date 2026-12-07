using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Kmt.Infrastructure.Ipc;

/// <summary>
/// 命名管道的访问控制：只允许**当前用户**与 <c>SYSTEM</c>。
///
/// 两条来自实测的选择：
///
///  1. **ACL 在创建时就带上**（<c>CreateNamedPipeW</c> + SECURITY_ATTRIBUTES），而不是"先建后改"。
///     先建后改存在一个窗口：管道已经存在、DACL 还是默认的，另一个账户可以在这个窗口里连上。
///     另外实测本机受限环境会拒绝 <c>SetSecurityInfo</c>（Win32 错误码 5），而创建时带 DACL 正常。
///  2. **读回用 <c>SE_KERNEL_OBJECT</c></b>（6）而不是 <c>SE_FILE_OBJECT</c></b>（1）：
///     对命名管道句柄传 1 会得到 ERROR_INVALID_PARAMETER(87)，传 6 才能读回真正的 DACL。
///     读回来是刻意的 —— 权限"设过"和"设对"是两件事，验收脚本要能断言 DACL 里到底有谁。
///
/// 为什么自己 P/Invoke 而不是用 <c>PipeSecurity</c>：`System.IO.Pipes.AccessControl` 里的类型在 .NET Core
/// 之后不随默认引用集提供，而本仓库的构建环境连不上 NuGet（显式 &lt;Reference&gt; 也解析不成可用引用）。
/// </summary>
public static class PipeAcl
{
    private const int SeKernelObject = 6;
    private const int DaclSecurityInformation = 0x00000004;
    private const int AclRevision = 2;
    private const int SecurityDescriptorRevision = 1;

    /// <summary>FILE_ALL_ACCESS：管道上的完全控制（含读、写、同步）。</summary>
    private const int FileAllAccess = 0x001F01FF;

    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;

    /// <summary>按"仅当前用户 + SYSTEM"创建**未连接**的管道服务端实例。</summary>
    public static NamedPipeServerStream CreateServer(string pipeName, int maxInstances)
    {
        IntPtr pAcl = IntPtr.Zero;
        IntPtr pSecurityDescriptor = IntPtr.Zero;
        IntPtr pUserSid = IntPtr.Zero;
        IntPtr pSystemSid = IntPtr.Zero;

        try
        {
            const int aclSize = 1024;   // 两条 ACE + 两个 SID 绰绰有余
            pAcl = Marshal.AllocHGlobal(aclSize);
            if (!InitializeAcl(pAcl, aclSize, AclRevision))
                throw new InvalidOperationException("InitializeAcl 失败，Win32 错误码 " + Marshal.GetLastWin32Error());

            pUserSid = AllocateSid(WindowsIdentity.GetCurrent().User
                                   ?? throw new InvalidOperationException("无法取得当前用户 SID"));
            if (!AddAccessAllowedAce(pAcl, AclRevision, FileAllAccess, pUserSid))
                throw new InvalidOperationException("AddAccessAllowedAce(当前用户) 失败，Win32 错误码 " + Marshal.GetLastWin32Error());

            pSystemSid = AllocateSid(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            if (!AddAccessAllowedAce(pAcl, AclRevision, FileAllAccess, pSystemSid))
                throw new InvalidOperationException("AddAccessAllowedAce(SYSTEM) 失败，Win32 错误码 " + Marshal.GetLastWin32Error());

            // SECURITY_DESCRIPTOR 是变长结构：x64 下 8 字节指针让它实际需要 40 字节左右，
            // 按 SECURITY_ATTRIBUTES 的大小（24）分配会越界写坏堆（实测表现为进程 STATUS_HEAP_CORRUPTION）。
            pSecurityDescriptor = Marshal.AllocHGlobal(128);
            if (!InitializeSecurityDescriptor(pSecurityDescriptor, SecurityDescriptorRevision))
                throw new InvalidOperationException("InitializeSecurityDescriptor 失败，Win32 错误码 " + Marshal.GetLastWin32Error());

            if (!SetSecurityDescriptorDacl(pSecurityDescriptor, true, pAcl, false))
                throw new InvalidOperationException("SetSecurityDescriptorDacl 失败，Win32 错误码 " + Marshal.GetLastWin32Error());

            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pSecurityDescriptor,
                InheritHandle = false,
            };

            string fullName = @"\\.\pipe\" + pipeName;
            IntPtr raw = CreateNamedPipeW(
                fullName,
                PipeAccessDuplex | FileFlagOverlapped,
                0,                                 // PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT
                (uint)Math.Max(maxInstances, 1),
                4096,                              // out buffer
                4096,                              // in buffer
                0,                                 // default timeout
                ref attributes);

            if (raw == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"CreateNamedPipeW 失败（{fullName}），Win32 错误码 {error}");
            }

            // 句柄所有权交给 NamedPipeServerStream：它释放时关闭管道。
            var handle = new SafePipeHandle(raw, ownsHandle: true);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            if (pSystemSid != IntPtr.Zero) Marshal.FreeHGlobal(pSystemSid);
            if (pUserSid != IntPtr.Zero) Marshal.FreeHGlobal(pUserSid);
            if (pAcl != IntPtr.Zero) Marshal.FreeHGlobal(pAcl);
            if (pSecurityDescriptor != IntPtr.Zero) Marshal.FreeHGlobal(pSecurityDescriptor);
        }
    }

    /// <summary>
    /// 读回管道句柄上的 DACL，返回被授权身份的显示名：
    /// 当前用户 → <c>当前用户</c>，本地系统 → <c>SYSTEM</c>，其它 → SID 字符串。
    /// 排序后返回，便于与期望值逐项比较（验收脚本据此断言"没有别人"）。
    /// </summary>
    public static List<string> Describe(SafePipeHandle handle)
    {
        var identities = new List<string>();
        IntPtr pSecurityDescriptor = IntPtr.Zero;

        try
        {
            uint result = GetSecurityInfo(
                handle,
                SeKernelObject,
                DaclSecurityInformation,
                out _,
                out _,
                out IntPtr pDacl,
                out _,
                out pSecurityDescriptor);

            if (result != 0)
                throw new InvalidOperationException($"GetSecurityInfo 失败，Win32 错误码 {result}");

            identities.AddRange(WalkAcl(pDacl));
        }
        finally
        {
            if (pSecurityDescriptor != IntPtr.Zero) LocalFree(pSecurityDescriptor);
        }

        identities.Sort(StringComparer.OrdinalIgnoreCase);
        return identities;
    }

    /// <summary>
    /// 遍历 ACL 里的 ACCESS_ALLOWED ACE，取出 SID 显示名。
    ///
    /// ACE 二进制布局（ACCESS_ALLOWED_ACE）：AceType(1) AceSize(2) AceFlags(2) Mask(4) Sid...
    /// ACL 头部：AclRevision(1) Sbz1(1) AclSize(2) AceCount(2) Sbz2(2)。
    /// 手工解析而不是调 GetAce：少一层封送，逻辑一眼能看懂。
    /// </summary>
    private static IEnumerable<string> WalkAcl(IntPtr pAcl)
    {
        var names = new List<string>();
        if (pAcl == IntPtr.Zero) return names;

        ushort aceCount = (ushort)Marshal.ReadInt16(pAcl, 4);
        int offset = 8;

        for (int i = 0; i < aceCount; i++)
        {
            byte aceType = Marshal.ReadByte(pAcl, offset);
            ushort aceSize = (ushort)Marshal.ReadInt16(pAcl, offset + 2);

            if (aceType == 0)   // ACCESS_ALLOWED_ACE_TYPE
            {
                names.Add(DescribeSid(pAcl + offset + 8));
            }

            offset += aceSize;
        }

        return names;
    }

    private static string DescribeSid(IntPtr pSid)
    {
        byte subAuthorityCount = Marshal.ReadByte(pSid, 1);
        int length = 8 + subAuthorityCount * 4;

        var bytes = new byte[length];
        Marshal.Copy(pSid, bytes, 0, length);
        var sid = new SecurityIdentifier(bytes, 0);

        if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid)) return "SYSTEM";

        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null && sid.Equals(currentUser)) return "当前用户";

        return sid.Value;
    }

    private static IntPtr AllocateSid(SecurityIdentifier sid)
    {
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);

        IntPtr buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeAcl(IntPtr pAcl, int nAclLength, int dwAclRevision);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddAccessAllowedAce(IntPtr pAcl, int dwAceRevision, int accessMask, IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeSecurityDescriptor(IntPtr pSecurityDescriptor, int dwRevision);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSecurityDescriptorDacl(IntPtr pSecurityDescriptor, [MarshalAs(UnmanagedType.Bool)] bool bDaclPresent, IntPtr pDacl, [MarshalAs(UnmanagedType.Bool)] bool bDaclDefaulted);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SecurityAttributes lpSecurityAttributes);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(
        SafePipeHandle handle, int objectType, int securityInfo,
        out IntPtr ppsidOwner, out IntPtr ppsidGroup, out IntPtr ppDacl, out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

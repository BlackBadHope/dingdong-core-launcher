using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DingDongCore;

public static class NtfsJunction
{
	private const uint GENERIC_WRITE = 0x40000000;
	private const uint FILE_SHARE_ALL = 0x00000007;
	private const uint OPEN_EXISTING = 3;
	private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
	private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
	private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
	private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(
		string lpFileName, uint dwDesiredAccess, uint dwShareMode,
		IntPtr lpSecurityAttributes, uint dwCreationDisposition,
		uint dwFlagsAndAttributes, IntPtr hTemplateFile);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(
		SafeFileHandle hDevice, uint dwIoControlCode,
		byte[] lpInBuffer, int nInBufferSize,
		IntPtr lpOutBuffer, int nOutBufferSize,
		out uint lpBytesReturned, IntPtr lpOverlapped);

	public static bool IsReparsePoint(string path) =>
		Directory.Exists(path) &&
		(File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

	public static string CreateOrReplace(string junctionPath, string targetDir, string allowedRootDir)
	{
		string fullTarget = NormalizeTarget(targetDir);
		string fullJunction = Path.GetFullPath(junctionPath);
		string fullRoot = Path.GetFullPath(allowedRootDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

		if (!fullJunction.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException($"Refusing to modify path outside engine root: {fullJunction}");

		if (!OperatingSystem.IsWindows())
		{
			if (IsReparsePoint(fullJunction))
				Directory.Delete(fullJunction, recursive: false);
			else if (Directory.Exists(fullJunction))
				Directory.Delete(fullJunction, recursive: true);
			Directory.CreateSymbolicLink(fullJunction, fullTarget);
			return "symlink";
		}

		if (IsReparsePoint(fullJunction))
		{
			string existing = new DirectoryInfo(fullJunction).LinkTarget;
			if (existing != null && string.Equals(NormalizeTarget(existing), fullTarget, StringComparison.OrdinalIgnoreCase))
				return "kept";
			// Safe non-recursive delete: removes ONLY the mount point, never enters Steam target.
			Directory.Delete(fullJunction, recursive: false);
		}
		else if (Directory.Exists(fullJunction))
		{
			Directory.Delete(fullJunction, recursive: true);
		}

		Directory.CreateDirectory(fullJunction);
		try
		{
			SetReparsePoint(fullJunction, fullTarget);
			return "junction";
		}
		catch (Win32Exception ex) when (ex.NativeErrorCode is 1 or 50 or 4390)
		{
			// Non-NTFS filesystem (e.g. exFAT/FAT32): safe full copy fallback.
			if (Directory.Exists(fullJunction))
				Directory.Delete(fullJunction, recursive: false);
			CopyDirectoryFallback(fullTarget, fullJunction);
			return "copy-fallback";
		}
		catch
		{
			if (Directory.Exists(fullJunction))
				Directory.Delete(fullJunction, recursive: false);
			throw;
		}
	}

	public static void SafeDelete(string junctionPath, string allowedRootDir)
	{
		string fullJunction = Path.GetFullPath(junctionPath);
		string fullRoot = Path.GetFullPath(allowedRootDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
		if (!fullJunction.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException($"Refusing to delete path outside engine root: {fullJunction}");

		if (IsReparsePoint(fullJunction))
			Directory.Delete(fullJunction, recursive: false);
		else if (Directory.Exists(fullJunction))
			Directory.Delete(fullJunction, recursive: true);
	}

	private static void SetReparsePoint(string junctionPath, string fullTarget)
	{
		byte[] subBytes = Encoding.Unicode.GetBytes(@"\??\" + fullTarget);
		byte[] printBytes = Encoding.Unicode.GetBytes(fullTarget);
		int pathBufferLen = subBytes.Length + 2 + printBytes.Length + 2;
		ushort reparseDataLen = checked((ushort)(8 + pathBufferLen));
		byte[] buf = new byte[8 + reparseDataLen];

		BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), IO_REPARSE_TAG_MOUNT_POINT);
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), reparseDataLen);
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 0);
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0);
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), checked((ushort)subBytes.Length));
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), checked((ushort)(subBytes.Length + 2)));
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), checked((ushort)printBytes.Length));

		Buffer.BlockCopy(subBytes, 0, buf, 16, subBytes.Length);
		Buffer.BlockCopy(printBytes, 0, buf, 16 + subBytes.Length + 2, printBytes.Length);

		using SafeFileHandle h = CreateFileW(
			junctionPath, GENERIC_WRITE, FILE_SHARE_ALL, IntPtr.Zero,
			OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);

		if (h.IsInvalid)
			throw new Win32Exception(Marshal.GetLastWin32Error());

		if (!DeviceIoControl(h, FSCTL_SET_REPARSE_POINT, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
			throw new Win32Exception(Marshal.GetLastWin32Error());
	}

	private static string NormalizeTarget(string p)
	{
		if (p.StartsWith(@"\??\", StringComparison.Ordinal) || p.StartsWith(@"\\?\", StringComparison.Ordinal))
			p = p[4..];
		string full = Path.GetFullPath(p);
		return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
	}

	private static void CopyDirectoryFallback(string sourceDir, string destDir)
	{
		Directory.CreateDirectory(destDir);
		foreach (string file in Directory.GetFiles(sourceDir))
			File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
		foreach (string sub in Directory.GetDirectories(sourceDir))
			CopyDirectoryFallback(sub, Path.Combine(destDir, Path.GetFileName(sub)));
	}
}

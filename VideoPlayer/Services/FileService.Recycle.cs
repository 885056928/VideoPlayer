using System.IO;
using System.Runtime.InteropServices;
using Serilog;
using VideoPlayer.Enums;
using VideoPlayer.Models;

namespace VideoPlayer.Services;

public sealed partial class FileService
{
    private const uint Silent = 0x0004;
    private const uint NoConfirmation = 0x0010;
    private const uint NoErrorUi = 0x0400;
    private const uint WarnBeforePermanentDelete = 0x4000;
    private const uint RecycleOnDelete = 0x00080000;
    private const uint EarlyFailure = 0x00100000;

    internal static ServiceResult RecycleVideo(string path)
    {
        IFileOperation? operation = null;
        IShellItem? item = null;
        try
        {
            var root = Path.GetPathRoot(path);
            if (root is null || !Path.IsPathFullyQualified(path)
                || root.StartsWith(@"\\", StringComparison.Ordinal)
                || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable)
                || !SupportedExtensions.Contains(Path.GetExtension(path))
                || (File.GetAttributes(path) & FileAttributes.Directory) != 0)
            {
                return ServiceResult.Failure(ErrorCode.InvalidPath, "该路径不是本地视频文件。", path);
            }

            var shellItemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, in shellItemId, out item));
            operation = (IFileOperation)new ShellFileOperation();
            // 让 Windows Shell 执行回收。若磁盘不支持回收，不由播放器改用永久删除。
            operation.SetOperationFlags(RecycleOnDelete | WarnBeforePermanentDelete
                | Silent | NoConfirmation | NoErrorUi | EarlyFailure);
            operation.DeleteItem(item, IntPtr.Zero);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            if (aborted || File.Exists(path))
            {
                return ServiceResult.Failure(ErrorCode.InvalidState, "文件未移入回收站。", path);
            }

            return ServiceResult.Success();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return ServiceResult.Failure(ErrorCode.FileNotFound, "本地文件已不存在。", path, exception);
        }
        catch (Exception exception) when (exception is COMException or IOException or UnauthorizedAccessException)
        {
            Log.Warning(exception, "Could not recycle video {Path}.", path);
            return ServiceResult.Failure(ErrorCode.NoPermission, "无法移入回收站，请检查文件占用、权限及磁盘回收站设置。", path, exception);
        }
        finally
        {
            if (operation is not null)
            {
                Marshal.ReleaseComObject(operation);
            }

            if (item is not null)
            {
                Marshal.ReleaseComObject(item);
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, in Guid interfaceId, out IShellItem item);

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    private class ShellFileOperation;

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem;

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        // 保留 Windows SDK 的槽位顺序，仅调用回收所需的方法。
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage(IntPtr message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, IntPtr name, IntPtr sink);
        void RenameItems(IntPtr items, IntPtr name);
        void MoveItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
        void MoveItems(IntPtr items, IntPtr destination);
        void CopyItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
        void CopyItems(IntPtr items, IntPtr destination);
        void DeleteItem(IShellItem item, IntPtr sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr destination, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}

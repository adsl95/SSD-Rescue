using System.Runtime.InteropServices;
using System.Text;

namespace SSDRescue;

internal static class VolumeIdentity
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool GetVolumeInformation(string root,StringBuilder? volumeName,int volumeNameSize,
        out uint serial,out uint maxComponentLength,out uint flags,StringBuilder? fileSystemName,int fileSystemNameSize);

    public static uint GetSerial(string path)
    {
        string root=Path.GetPathRoot(Path.GetFullPath(path))??throw new IOException("无法确定源目录所在卷。");
        if(!GetVolumeInformation(root,null,0,out uint serial,out _,out _,null,0))
            throw new IOException($"读取卷序列号失败，Win32 错误 {Marshal.GetLastWin32Error()}。");
        return serial;
    }

    public static string GetVolumeLabel(string path)
    {
        try
        {
            string root=Path.GetPathRoot(Path.GetFullPath(path))??"";
            var drive=new DriveInfo(root);
            return drive.IsReady?drive.VolumeLabel:"";
        }
        catch{return "";}
    }

    public static string GetDisplayName(string path)
    {
        string root=Path.GetPathRoot(Path.GetFullPath(path))??"";
        string label=GetVolumeLabel(path);
        if(!string.IsNullOrWhiteSpace(label))return label;
        string drive=root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        if(drive.Length==0)drive=root;
        return $"本地磁盘 ({drive})";
    }
}

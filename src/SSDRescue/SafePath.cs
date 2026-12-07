namespace SSDRescue;

internal static class SafePath
{
    public static string UnderRoot(string root,string relative)
    {
        string fullRoot=Path.GetFullPath(root);
        string prefix=fullRoot.EndsWith(Path.DirectorySeparatorChar)?fullRoot:fullRoot+Path.DirectorySeparatorChar;
        string candidate=Path.GetFullPath(Path.Combine(fullRoot,relative));
        if(!candidate.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
            throw new IOException("任务文件清单中的相对路径越出了所选目录，已拒绝访问："+relative);
        return candidate;
    }
}

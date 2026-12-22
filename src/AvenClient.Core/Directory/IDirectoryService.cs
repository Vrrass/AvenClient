using AvenClient.Core.Common;

namespace AvenClient.Core.Directory;

public interface IDirectoryService
{
    void EnsureDirectory(string path);
    bool DirectoryExists(string path);
    bool FileExists(string path);
    Result EnsureInstanceDirectories(AvenClient.Core.Instances.IInstance instance);
}

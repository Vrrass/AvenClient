using AvenClient.Core.Common;
using AvenClient.Core.Configuration;

namespace AvenClient.Core.Java;

public interface IJavaService
{
    Result<JavaInfo> DetectJava();
    Result<JavaInfo> GetSavedJava();
    Result SaveJava(JavaInfo javaInfo);
    Result<bool> IsJavaValid(JavaInfo javaInfo);
    Result InstallJava21();
    string JavaExecutableOrDefault(JavaInfo javaInfo);
}

using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    [JsonRpcMethod("powershell/setEditorSession", UseSingleObjectParameterDeserialization = true)]
    public void SetEditorSession(EditorSessionParams value)
    {
        EnsureRunning();
        if (!canShowDocuments)
            throw new LocalRpcException("The client cannot open documents.") { ErrorCode = -32600 };

        try
        {
            terminalEditor.SetSession(value);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new LocalRpcException("Invalid PowerShell editor session endpoint.") { ErrorCode = -32602 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalRpcException("Could not start the PowerShell editor session.") { ErrorCode = -32803 };
        }
    }
}

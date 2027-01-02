namespace OpenQCY_Desktop.Bluetooth;

public interface IExplicitDisconnectConnection
{
    void ConfirmHandshake();
    void RequestDisconnectOnDispose();
}

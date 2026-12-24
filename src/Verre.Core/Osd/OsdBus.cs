using Verre.Core.Contracts;

namespace Verre.Core.Osd;

public sealed class OsdBus : IOsdBus
{
    public event EventHandler<OsdNotification>? Notified;

    public void Publish(OsdNotification notification)
    {
        Notified?.Invoke(this, notification);
    }
}

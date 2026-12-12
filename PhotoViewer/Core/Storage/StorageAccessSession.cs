namespace PhotoViewer.Core.Storage;

public interface IStorageAccessSession : IDisposable
{
    void Attach(IStorageItemRef item);
}

public interface IStorageAccessSessionFactory
{
    IStorageAccessSession Create(IStorageItemRef root);
}

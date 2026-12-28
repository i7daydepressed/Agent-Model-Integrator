namespace Ami.Configuration;

internal interface IProviderVault {
    // только отсутствие записи дает null, отказ хранилища прерывает операцию
    string? Read(string providerId);
    void Write(string providerId, string key);
    void Delete(string providerId);
}

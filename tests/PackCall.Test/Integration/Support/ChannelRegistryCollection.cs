namespace PackCall.Core.Test;

// Тесты, меняющие состав реестра каналов или проверяющие точный список, выполняются последовательно.
[CollectionDefinition("ChannelRegistry", DisableParallelization = true)]
public sealed class ChannelRegistryCollection;

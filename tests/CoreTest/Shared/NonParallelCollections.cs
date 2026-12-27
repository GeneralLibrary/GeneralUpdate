using Xunit;

namespace CoreTest.Shared;

/// <summary>
///     Tests that mutate the process-wide <c>HttpClientProvider</c> statics (shared client
///     auth provider, extra headers, SSL policy) — they must not run alongside anything
///     that performs HTTP traffic.
/// </summary>
[CollectionDefinition("NonParallel_HttpClientProvider", DisableParallelization = true)]
public class NonParallelHttpClientProviderCollection { }

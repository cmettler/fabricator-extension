// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;

namespace Fabricator.Iceberg;

/// <summary>
/// Signs every request to a REST catalog with an Entra bearer token from the azure secret the ATTACH names (service
/// principal, managed identity, CLI chain: whatever the secret's provider resolves to). For Microsoft Fabric's OneLake
/// Iceberg REST catalog (<c>https://onelake.table.fabric.microsoft.com/iceberg</c>), whose tokens are for the storage
/// audience. The credential caches the token and renews it before it expires.
/// </summary>
internal sealed class AzureBearerHandler : DelegatingHandler
{
    private readonly TokenCredential _credential;
    private readonly TokenRequestContext _context;

    public AzureBearerHandler(HttpMessageHandler inner, TokenCredential credential, string scope) : base(inner)
    {
        _credential = credential;
        _context = new TokenRequestContext(new[] { scope });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                                 CancellationToken cancellationToken)
    {
        var token = await _credential.GetTokenAsync(_context, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

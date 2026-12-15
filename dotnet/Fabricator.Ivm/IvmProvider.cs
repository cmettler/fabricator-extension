// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using Fabricator.Bridge;

namespace Fabricator.Ivm;

/// <summary>
/// The ivm experiment: global functions only, no catalog. Discovered like every built-in provider assembly, by
/// the <c>Fabricator*.dll</c> glob of the managed directory, so publishing it (publish-managed.ps1 -IncludeIvm) is
/// the whole declaration.
/// </summary>
public sealed class IvmProvider : IProvider
{
    public string Name => "ivm";

    public bool HostsCatalog => false;

    public IEnumerable<ITableFunction> GlobalTableFunctions => new ITableFunction[] { new IvmDeltaFunction() };

    public string BuildConnectionString(string secretType, IReadOnlyDictionary<string, string> fields,
                                        string baseConnString) =>
        throw new NotSupportedException("ivm: global functions only, nothing to attach.");

    public IProviderCatalog OpenCatalog(string connectionString, string optionsJson) =>
        throw new NotSupportedException("ivm: global functions only, nothing to attach.");
}

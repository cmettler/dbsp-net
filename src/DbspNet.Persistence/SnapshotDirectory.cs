// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;
using DbspNet.Core.IO;

namespace DbspNet.Persistence;

/// <summary>
/// <see cref="ITableFileSystem"/>-backed implementation of
/// <see cref="ISnapshotWriter"/> and <see cref="ISnapshotReader"/>.
/// One context wraps an <see cref="ITableFileSystem"/> and a key prefix
/// (the operator's subdirectory inside the snapshot tree) — operators
/// read and write whatever named artifacts they need under that prefix.
/// </summary>
internal sealed class TableFileSystemSnapshotContext : ISnapshotWriter, ISnapshotReader
{
    private readonly ITableFileSystem _fs;
    private readonly string _prefix;

    // The operator's own directory, ending in '/': the prefix, but for a scoped context, whose prefix goes
    // on with the beginning of its files' names.
    private readonly string _directory;

    public TableFileSystemSnapshotContext(
        ITableFileSystem fs, string prefix, Runs.CheckpointSession? session = null, SnapshotFiles? files = null)
    {
        _fs = fs;
        // Normalise: ensure prefix ends with '/' so file keys concatenate cleanly.
        _prefix = prefix.EndsWith('/') ? prefix : prefix + "/";
        _directory = _prefix;
        Session = session;
        Files = files;
    }

    private TableFileSystemSnapshotContext(TableFileSystemSnapshotContext outer, string prefix)
    {
        _fs = outer._fs;
        _prefix = outer._prefix + prefix;
        _directory = outer._directory;
        Session = outer.Session;
        Files = outer.Files;
    }

    /// <summary>A context of its own (not a wrapper), so an inner operator's traces write and read run
    /// chains as an outer one's do.</summary>
    public ISnapshotWriter Scoped(string prefix) => new TableFileSystemSnapshotContext(this, prefix);

    ISnapshotReader ISnapshotReader.Scoped(string prefix) => new TableFileSystemSnapshotContext(this, prefix);

    /// <summary>The snapshot directory's file digests (docs/design-robustness.md, Phase 2): written
    /// files are recorded there, and read files are checked against it before they are decoded. Null
    /// only outside a snapshot (scratch tools), where nothing is recorded or checked.</summary>
    internal SnapshotFiles? Files { get; }

    /// <summary>The store, for files outside this prefix (runs, which snapshots share).</summary>
    internal ITableFileSystem FileSystem => _fs;

    /// <summary>What every key of this context begins with: the operator's directory and '/', then in a
    /// scoped context the beginning of its files' names.</summary>
    internal string Prefix => _prefix;

    /// <summary>The checkpoint this writer belongs to, when it may write incremental runs
    /// (docs/design-durable-state.md §1f, increment 3); null otherwise.</summary>
    internal Runs.CheckpointSession? Session { get; }

    public async ValueTask<ISequentialFile> CreateAsync(string filename, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);
        var path = _prefix + filename;
        var file = await _fs.CreateAsync(path, overwrite: true, cancellationToken).ConfigureAwait(false);
        return Files is { Reading: false } files ? files.Track(path, file) : file;
    }

    public ValueTask<IRandomAccessFile> OpenReadAsync(string filename, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);
        return Files is { Reading: true } files
            ? files.OpenCheckedAsync(_fs, _prefix + filename, cancellationToken)
            : _fs.OpenReadAsync(_prefix + filename, cancellationToken);
    }

    public async ValueTask<bool> ExistsAsync(string filename, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filename);

        // Read from a snapshot, a file exists if its manifest lists it: a listed file that is gone
        // fails when it is opened, never reads as state that was not there.
        var listed = Files is { Reading: true } files
            ? files.Listed(_prefix + filename) is not null
            : await _fs.ExistsAsync(_prefix + filename, cancellationToken).ConfigureAwait(false);
        return listed || await ChainAsync(filename, cancellationToken).ConfigureAwait(false) is not null;
    }

    // The run index of the directory this operator directory sits in ("{dir}/op-{i}/" → "{dir}/runs.txt"),
    // read once per context (docs/design-durable-state.md §1f, increment 3).
    private Task<Runs.RunIndex?>? _index;

    /// <summary>The chain the parent directory's run index records for <paramref name="filename"/>, or null.</summary>
    internal async ValueTask<Runs.RunChain?> ChainAsync(string filename, CancellationToken cancellationToken = default)
    {
        var trimmed = _directory.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        if (slash < 0)
        {
            return null;
        }

        _index ??= Runs.RunIndex.ReadAsync(_fs, trimmed[..slash], Files, cancellationToken).AsTask();
        var index = await _index.ConfigureAwait(false);
        return index?.Find(trimmed[(slash + 1)..] + "/" + _prefix[_directory.Length..] + filename, _fs);
    }
}

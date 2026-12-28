using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.SystemLogs;

public class SystemLogBuffer : ISystemLogBuffer
{
    private readonly record struct StoredEntry(LogLevel Level, SystemLogEntry Entry);

    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly StoredEntry[] _entries;
    private int _start;
    private int _count;
    private int _errorCount;
    private int _warningCount;
    private int _infoCount;
    private int _debugCount;
    private long _nextId;

    public SystemLogBuffer(int capacity = 2500)
    {
        _capacity = capacity > 0 ? capacity : 2500;
        _entries = new StoredEntry[_capacity];
    }

    public void Enqueue(LogLevel logLevel, EventId eventId, string category, string message, Exception? exception)
    {
        var formattedException = exception?.ToString();
        var levelString = logLevel switch
        {
            LogLevel.Trace => "Trace",
            LogLevel.Debug => "Debug",
            LogLevel.Information => "Information",
            LogLevel.Warning => "Warning",
            LogLevel.Error => "Error",
            LogLevel.Critical => "Critical",
            _ => "Information"
        };

        var normalizedLevel = logLevel switch
        {
            LogLevel.Trace or LogLevel.Debug or LogLevel.Information or LogLevel.Warning or LogLevel.Error or LogLevel.Critical => logLevel,
            _ => LogLevel.Information
        };

        lock (_lock)
        {
            _nextId++;
            var entry = new SystemLogEntry(
                Id: _nextId,
                Timestamp: DateTimeOffset.UtcNow,
                LogLevel: levelString,
                Category: category,
                Message: message,
                Exception: formattedException,
                EventId: eventId.Id != 0 ? eventId.Id : null,
                EventName: !string.IsNullOrEmpty(eventId.Name) ? eventId.Name : null
            );

            if (_count == _capacity)
            {
                DecrementCounter(_entries[_start].Level);
                _entries[_start] = new StoredEntry(normalizedLevel, entry);
                _start = (_start + 1) % _capacity;
            }
            else
            {
                var insertIdx = (_start + _count) % _capacity;
                _entries[insertIdx] = new StoredEntry(normalizedLevel, entry);
                _count++;
            }

            IncrementCounter(normalizedLevel);
        }
    }

    public SystemLogResponse Query(
        string? level = null,
        string? minLevel = null,
        string? category = null,
        string? search = null,
        long? sinceId = null,
        int limit = 200,
        bool tail = true)
    {
        var hasLevel = !string.IsNullOrWhiteSpace(level);
        LogLevel parsedMinLevel = LogLevel.Trace;
        var hasMinLevel = !string.IsNullOrWhiteSpace(minLevel) && Enum.TryParse(minLevel, true, out parsedMinLevel);
        var effectiveMinLevel = hasMinLevel ? parsedMinLevel : LogLevel.Trace;
        var hasCategory = !string.IsNullOrWhiteSpace(category);
        var hasSearch = !string.IsNullOrWhiteSpace(search);
        var effectiveLimit = Math.Clamp(limit, 1, 1000);

        lock (_lock)
        {
            var paged = new List<SystemLogEntry>(Math.Min(effectiveLimit, _count));
            var totalAvailable = 0;

            if (tail)
            {
                for (var i = _count - 1; i >= 0; i--)
                {
                    var idx = (_start + i) % _capacity;
                    var stored = _entries[idx];
                    if (sinceId.HasValue && stored.Entry.Id <= sinceId.Value)
                    {
                        break; // IDs are strictly monotonic
                    }

                    if (!MatchesFilters(stored, hasLevel, level, hasMinLevel, effectiveMinLevel, hasCategory, category, hasSearch, search))
                    {
                        continue;
                    }

                    totalAvailable++;
                    if (paged.Count < effectiveLimit)
                    {
                        paged.Add(stored.Entry);
                    }
                }

                paged.Reverse();
            }
            else
            {
                for (var i = 0; i < _count; i++)
                {
                    var idx = (_start + i) % _capacity;
                    var stored = _entries[idx];
                    if (sinceId.HasValue && stored.Entry.Id <= sinceId.Value)
                    {
                        continue;
                    }

                    if (!MatchesFilters(stored, hasLevel, level, hasMinLevel, effectiveMinLevel, hasCategory, category, hasSearch, search))
                    {
                        continue;
                    }

                    totalAvailable++;
                    if (paged.Count < effectiveLimit)
                    {
                        paged.Add(stored.Entry);
                    }
                }
            }

            return new SystemLogResponse(paged, GetStatsInternal(), totalAvailable);
        }
    }

    private static bool MatchesFilters(
        StoredEntry stored,
        bool hasLevel,
        string? level,
        bool hasMinLevel,
        LogLevel minLevel,
        bool hasCategory,
        string? category,
        bool hasSearch,
        string? search)
    {
        if (hasLevel && !string.Equals(stored.Entry.LogLevel, level, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (hasMinLevel && stored.Level < minLevel)
        {
            return false;
        }

        if (hasCategory && !stored.Entry.Category.Contains(category!, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (hasSearch)
        {
            var e = stored.Entry;
            if (!e.Message.Contains(search!, StringComparison.OrdinalIgnoreCase) &&
                (e.Exception == null || !e.Exception.Contains(search!, StringComparison.OrdinalIgnoreCase)) &&
                !e.Category.Contains(search!, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public SystemLogStats GetStats()
    {
        lock (_lock)
        {
            return GetStatsInternal();
        }
    }

    private SystemLogStats GetStatsInternal() => new(
        TotalCount: _count,
        ErrorCount: _errorCount,
        WarningCount: _warningCount,
        InfoCount: _infoCount,
        DebugCount: _debugCount,
        Capacity: _capacity
    );

    private void IncrementCounter(LogLevel level)
    {
        switch (level)
        {
            case LogLevel.Critical:
            case LogLevel.Error:
                _errorCount++;
                break;
            case LogLevel.Warning:
                _warningCount++;
                break;
            case LogLevel.Information:
                _infoCount++;
                break;
            case LogLevel.Debug:
            case LogLevel.Trace:
                _debugCount++;
                break;
        }
    }

    private void DecrementCounter(LogLevel level)
    {
        switch (level)
        {
            case LogLevel.Critical:
            case LogLevel.Error:
                _errorCount--;
                break;
            case LogLevel.Warning:
                _warningCount--;
                break;
            case LogLevel.Information:
                _infoCount--;
                break;
            case LogLevel.Debug:
            case LogLevel.Trace:
                _debugCount--;
                break;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_entries, 0, _entries.Length);
            _start = 0;
            _count = 0;
            _errorCount = 0;
            _warningCount = 0;
            _infoCount = 0;
            _debugCount = 0;
        }
    }
}

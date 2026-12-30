namespace Kern.Redis.Drivers;

internal static class RedisAuthSessionScripts
{
    public const string Create = """
        local nowMs
        if ARGV[6] == '1' then
            nowMs = tonumber(ARGV[7])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        if redis.call('EXISTS', KEYS[2]) == 1 then
            return -1
        end
        if redis.call('EXISTS', KEYS[1]) == 1 then
            return -2
        end
        local sid = ARGV[1]
        local expMs = tonumber(ARGV[5])
        redis.call('HSET', KEYS[1],
            'id', sid,
            'kh', ARGV[2],
            'uid', ARGV[3],
            'ukh', ARGV[9],
            't', ARGV[4],
            'ca', tostring(nowMs),
            'la', tostring(nowMs),
            'ea', tostring(expMs))
        redis.call('SET', KEYS[2], sid)
        redis.call('ZADD', KEYS[3], expMs, sid)
        redis.call('ZADD', KEYS[4], expMs, sid)
        redis.call('ZADD', KEYS[5], expMs, sid)
        if ARGV[8] == '1' then
            if expMs > nowMs then
                redis.call('PEXPIREAT', KEYS[1], expMs)
                redis.call('PEXPIREAT', KEYS[2], expMs)
            else
                redis.call('PEXPIRE', KEYS[1], 1)
                redis.call('PEXPIRE', KEYS[2], 1)
            end
        end
        return 1
        """;

    public const string GetActiveByKeyHash = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local sid = redis.call('GET', KEYS[1])
        if not sid then
            return false
        end
        local sessionKey = ARGV[1] .. sid
        local row = redis.call('HMGET', sessionKey, 'id', 'uid', 't', 'ca', 'la', 'ea', 'ra')
        if not row[1] then
            redis.call('DEL', KEYS[1])
            return false
        end
        if row[7] ~= false then
            return false
        end
        local expMs = tonumber(row[6])
        if not expMs or expMs <= nowMs then
            return false
        end
        redis.call('HSET', sessionKey, 'la', tostring(nowMs))
        return { row[1], row[2], row[3], row[4], tostring(nowMs), row[6] }
        """;

    public const string RenewByKeyHash = """
        local nowMs
        if ARGV[4] == '1' then
            nowMs = tonumber(ARGV[5])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local sid = redis.call('GET', KEYS[1])
        if not sid then
            return 0
        end
        local sessionKey = ARGV[1] .. sid
        local row = redis.call('HMGET', sessionKey, 'ea', 'ra', 'ukh')
        if not row[1] then
            return 0
        end
        if row[2] ~= false then
            return 0
        end
        local currentExp = tonumber(row[1])
        if not currentExp or currentExp <= nowMs then
            return 0
        end
        local newExp = tonumber(ARGV[3])
        redis.call('HSET', sessionKey, 't', ARGV[2], 'la', tostring(nowMs), 'ea', tostring(newExp))
        redis.call('ZADD', KEYS[2], newExp, sid)
        redis.call('ZADD', KEYS[3], newExp, sid)
        if row[3] then
            redis.call('ZADD', ARGV[7] .. row[3], newExp, sid)
        end
        if ARGV[6] == '1' then
            if newExp > nowMs then
                redis.call('PEXPIREAT', sessionKey, newExp)
                redis.call('PEXPIREAT', KEYS[1], newExp)
            else
                redis.call('PEXPIRE', sessionKey, 1)
                redis.call('PEXPIRE', KEYS[1], 1)
            end
        end
        return 1
        """;

    public const string RevokeByKeyHash = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local sid = redis.call('GET', KEYS[1])
        if not sid then
            return false
        end
        local sessionKey = ARGV[1] .. sid
        local row = redis.call('HMGET', sessionKey, 'ra', 'ukh')
        if redis.call('EXISTS', sessionKey) == 0 then
            return false
        end
        if row[1] ~= false then
            return false
        end
        redis.call('HSET', sessionKey, 'ra', tostring(nowMs))
        redis.call('ZREM', KEYS[2], sid)
        if row[2] then
            redis.call('ZREM', ARGV[4] .. row[2], sid)
        end
        redis.call('SADD', KEYS[3], sid)
        return sid
        """;

    public const string RevokeById = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        if redis.call('EXISTS', KEYS[1]) == 0 then
            return 0
        end
        local row = redis.call('HMGET', KEYS[1], 'ra', 'ukh')
        if row[1] ~= false then
            return 0
        end
        redis.call('HSET', KEYS[1], 'ra', tostring(nowMs))
        redis.call('ZREM', KEYS[2], ARGV[1])
        if row[2] then
            redis.call('ZREM', ARGV[4] .. row[2], ARGV[1])
        end
        redis.call('SADD', KEYS[3], ARGV[1])
        return 1
        """;

    public const string RevokeAllForUser = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local candidates = redis.call('ZRANGEBYSCORE', KEYS[1], '(' .. tostring(nowMs), '+inf')
        local revoked = {}
        for i = 1, #candidates do
            local sid = candidates[i]
            local sessionKey = ARGV[1] .. sid
            if redis.call('EXISTS', sessionKey) == 1 then
                local row = redis.call('HMGET', sessionKey, 'ra', 'ea')
                local ea = tonumber(row[2])
                if row[1] == false and ea and ea > nowMs then
                    redis.call('HSET', sessionKey, 'ra', tostring(nowMs))
                    redis.call('ZREM', KEYS[2], sid)
                    redis.call('SADD', KEYS[3], sid)
                    revoked[#revoked + 1] = sid
                end
            end
            redis.call('ZREM', KEYS[1], sid)
        end
        return revoked
        """;

    public const string ListActive = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local sids = redis.call('ZRANGEBYSCORE', KEYS[1], '(' .. tostring(nowMs), '+inf')
        local rows = {}
        for i = 1, #sids do
            local sid = sids[i]
            local row = redis.call('HMGET', ARGV[1] .. sid, 'id', 'uid', 'ca', 'la', 'ea', 'ra')
            if row[1] and row[6] == false then
                local ea = tonumber(row[5])
                if ea and ea > nowMs then
                    rows[#rows + 1] = { row[1], row[2], row[3], row[4], row[5] }
                end
            end
        end
        return rows
        """;

    public const string PruneRevokedBatch = """
        local sids = redis.call('SPOP', KEYS[1], tonumber(ARGV[4]))
        local deleted = 0
        for i = 1, #sids do
            local sid = sids[i]
            local sessionKey = ARGV[1] .. sid
            local meta = redis.call('HMGET', sessionKey, 'kh', 'ukh')
            if redis.call('DEL', sessionKey) > 0 then
                deleted = deleted + 1
            end
            if meta[1] then
                local lookupKey = ARGV[2] .. meta[1]
                if redis.call('GET', lookupKey) == sid then
                    redis.call('DEL', lookupKey)
                end
            end
            if meta[2] then
                redis.call('ZREM', ARGV[3] .. meta[2], sid)
            end
            redis.call('ZREM', KEYS[2], sid)
            redis.call('ZREM', KEYS[3], sid)
        end
        return { #sids, deleted }
        """;

    public const string PruneExpiredBatch = """
        local nowMs
        if ARGV[4] == '1' then
            nowMs = tonumber(ARGV[5])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local sids = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, tonumber(ARGV[6]))
        local deleted = 0
        for i = 1, #sids do
            local sid = sids[i]
            local sessionKey = ARGV[1] .. sid
            local meta = redis.call('HMGET', sessionKey, 'kh', 'ukh')
            if redis.call('DEL', sessionKey) > 0 then
                deleted = deleted + 1
            end
            if meta[1] then
                local lookupKey = ARGV[2] .. meta[1]
                if redis.call('GET', lookupKey) == sid then
                    redis.call('DEL', lookupKey)
                end
            end
            if meta[2] then
                redis.call('ZREM', ARGV[3] .. meta[2], sid)
            end
            redis.call('ZREM', KEYS[2], sid)
            redis.call('SREM', KEYS[3], sid)
            redis.call('ZREM', KEYS[1], sid)
        end
        return { #sids, deleted }
        """;
}

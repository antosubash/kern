namespace Kern.Redis.Drivers;

internal static class RedisQueueLuaScripts
{
    public const string Push = """
        local nowMs
        if ARGV[9] == '1' then
            nowMs = tonumber(ARGV[10])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local delayMs = tonumber(ARGV[6])
        local availMs = nowMs + delayMs
        local dedupHash = ARGV[7]
        if dedupHash ~= '' then
            local existingId = redis.call('HGET', KEYS[3], dedupHash)
            if existingId then
                if ARGV[8] == '1' then
                    local existingJobKey = ARGV[1] .. existingId
                    if redis.call('EXISTS', existingJobKey) == 1 and not redis.call('HGET', existingJobKey, 'lt') then
                        redis.call('HSET', existingJobKey, 't', ARGV[3], 'p', ARGV[4], 'ma', ARGV[5], 'av', tostring(availMs))
                        local paddedExisting = string.format('%016d', tonumber(existingId))
                        redis.call('ZADD', KEYS[2], availMs, paddedExisting)
                        return { 1, tonumber(existingId) }
                    end
                end
                return { 0, 0 }
            end
        end
        local id = redis.call('INCR', KEYS[1])
        local idStr = tostring(id)
        local padded = string.format('%016d', id)
        local jobKey = ARGV[1] .. idStr
        redis.call('HSET', jobKey, 'id', idStr, 'q', ARGV[2], 't', ARGV[3], 'p', ARGV[4], 'a', '0', 'ma', ARGV[5], 'av', tostring(availMs))
        if dedupHash ~= '' then
            redis.call('HSET', jobKey, 'dkh', dedupHash)
            redis.call('HSET', KEYS[3], dedupHash, idStr)
        end
        redis.call('ZADD', KEYS[2], availMs, padded)
        return { 1, id }
        """;

    public const string ReserveBatch = """
        local nowMs
        if ARGV[5] == '1' then
            nowMs = tonumber(ARGV[6])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local batchSize = tonumber(ARGV[2])
        local leaseMs = tonumber(ARGV[3])
        local workerId = ARGV[4]
        local reservedUntilMs = nowMs + leaseMs
        local members = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, batchSize)
        local results = {}
        for i = 1, #members do
            local padded = members[i]
            local idStr = tostring(tonumber(padded))
            local jobKey = ARGV[1] .. idStr
            redis.call('ZREM', KEYS[1], padded)
            local vals = redis.call('HMGET', jobKey, 'q', 't', 'p', 'a', 'ma')
            if vals[1] then
                local attempts = (tonumber(vals[4]) or 0) + 1
                local leaseToken = ARGV[6 + i]
                redis.call('HSET', jobKey, 'a', tostring(attempts), 'lt', leaseToken, 'ru', tostring(reservedUntilMs), 'rb', workerId)
                redis.call('ZADD', KEYS[2], reservedUntilMs, padded)
                redis.call('SADD', KEYS[3], padded)
                results[#results + 1] = { idStr, vals[1], vals[2], vals[3], tostring(attempts), vals[5], leaseToken, tostring(reservedUntilMs) }
            end
        end
        return results
        """;

    public const string ReapExpired = """
        local nowMs
        if ARGV[3] == '1' then
            nowMs = tonumber(ARGV[4])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, tonumber(ARGV[5]))
        local reaped = 0
        for i = 1, #expired do
            local padded = expired[i]
            local idStr = tostring(tonumber(padded))
            local jobKey = ARGV[1] .. idStr
            redis.call('ZREM', KEYS[1], padded)
            local vals = redis.call('HMGET', jobKey, 'q', 'av')
            if vals[1] then
                local q = vals[1]
                local av = tonumber(vals[2]) or nowMs
                redis.call('HDEL', jobKey, 'lt', 'ru', 'rb')
                redis.call('SREM', ARGV[2] .. q .. ':reserved', padded)
                redis.call('ZADD', ARGV[2] .. q .. ':ready', av, padded)
                reaped = reaped + 1
            end
        end
        return { #expired, reaped }
        """;

    public const string RenewLease = """
        local nowMs
        if ARGV[4] == '1' then
            nowMs = tonumber(ARGV[5])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local currentLt = redis.call('HGET', KEYS[1], 'lt')
        if currentLt ~= ARGV[2] then
            return 0
        end
        local newUntil = nowMs + tonumber(ARGV[3])
        redis.call('HSET', KEYS[1], 'ru', tostring(newUntil))
        redis.call('ZADD', KEYS[2], newUntil, ARGV[1])
        return 1
        """;

    public const string Ack = """
        local vals = redis.call('HMGET', KEYS[1], 'lt', 'q', 'dkh')
        if vals[1] ~= ARGV[2] then
            return 0
        end
        local q = vals[2]
        local dkh = vals[3]
        redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[1])
        redis.call('SREM', ARGV[3] .. q .. ':reserved', ARGV[1])
        if dkh and dkh ~= '' then
            redis.call('HDEL', ARGV[3] .. q .. ':dedup', dkh)
        end
        return 1
        """;

    public const string Release = """
        local nowMs
        if ARGV[6] == '1' then
            nowMs = tonumber(ARGV[7])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local vals = redis.call('HMGET', KEYS[1], 'lt', 'q', 'a')
        if vals[1] ~= ARGV[2] then
            return 0
        end
        local q = vals[2]
        local attempts = tonumber(vals[3]) or 0
        if ARGV[4] == '1' and attempts > 0 then
            attempts = attempts - 1
        end
        local availMs = nowMs + tonumber(ARGV[3])
        redis.call('HDEL', KEYS[1], 'lt', 'ru', 'rb')
        redis.call('HSET', KEYS[1], 'a', tostring(attempts), 'av', tostring(availMs))
        redis.call('ZREM', KEYS[2], ARGV[1])
        redis.call('SREM', ARGV[5] .. q .. ':reserved', ARGV[1])
        redis.call('ZADD', ARGV[5] .. q .. ':ready', availMs, ARGV[1])
        return 1
        """;

    public const string Fail = """
        local nowMs
        if ARGV[7] == '1' then
            nowMs = tonumber(ARGV[8])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local vals = redis.call('HMGET', KEYS[1], 'lt', 'q', 't', 'p', 'a', 'ma', 'dkh')
        if vals[1] ~= ARGV[2] then
            return 0
        end
        local q, t, p, a, ma, dkh = vals[2], vals[3], vals[4], vals[5], vals[6], vals[7]
        redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[1])
        redis.call('SREM', ARGV[5] .. q .. ':reserved', ARGV[1])
        if dkh and dkh ~= '' then
            redis.call('HDEL', ARGV[5] .. q .. ':dedup', dkh)
        end
        local fid = redis.call('INCR', KEYS[3])
        local fidStr = tostring(fid)
        local paddedFid = string.format('%016d', fid)
        local fkey = ARGV[6] .. fidStr
        redis.call('HSET', fkey, 'id', fidStr, 'q', q, 't', t, 'p', p, 'et', ARGV[3], 'em', ARGV[4], 'a', a, 'ma', ma, 'fa', tostring(nowMs))
        redis.call('ZADD', KEYS[4], nowMs, paddedFid)
        redis.call('SADD', ARGV[5] .. q .. ':failed', paddedFid)
        return 1
        """;

    public const string GetSizes = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local pending = redis.call('ZCOUNT', KEYS[1], '-inf', nowMs)
        local delayed = redis.call('ZCOUNT', KEYS[1], '(' .. tostring(nowMs), '+inf')
        local reserved = redis.call('SCARD', KEYS[2])
        local failed = redis.call('SCARD', KEYS[3])
        return { pending, delayed, reserved, failed }
        """;

    public const string GetFailed = """
        local limit = tonumber(ARGV[2])
        local members = redis.call('ZREVRANGE', KEYS[1], 0, limit - 1)
        local rows = {}
        for i = 1, #members do
            local fidStr = tostring(tonumber(members[i]))
            local vals = redis.call('HMGET', ARGV[1] .. fidStr, 'id', 'q', 't', 'p', 'et', 'em', 'a', 'fa')
            if vals[1] then
                rows[#rows + 1] = vals
            end
        end
        return rows
        """;

    public const string RetryFailed = """
        local nowMs
        if ARGV[5] == '1' then
            nowMs = tonumber(ARGV[6])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local function requeue(paddedFid, rawFid)
            local fidStr = rawFid or tostring(tonumber(paddedFid))
            local fkey = ARGV[2] .. fidStr
            local vals = redis.call('HMGET', fkey, 'q', 't', 'p', 'a', 'ma')
            if not vals[1] then
                redis.call('ZREM', KEYS[2], paddedFid)
                return 0
            end
            local q, t, p = vals[1], vals[2], vals[3]
            local attempts = tonumber(vals[4]) or 0
            local maxAttempts = tonumber(vals[5]) or math.max(attempts, 3)
            redis.call('DEL', fkey)
            redis.call('ZREM', KEYS[2], paddedFid)
            redis.call('SREM', ARGV[3] .. q .. ':failed', paddedFid)
            local id = redis.call('INCR', KEYS[1])
            local idStr = tostring(id)
            local paddedId = string.format('%016d', id)
            redis.call('HSET', ARGV[1] .. idStr, 'id', idStr, 'q', q, 't', t, 'p', p, 'a', '0', 'ma', tostring(maxAttempts), 'av', tostring(nowMs))
            redis.call('ZADD', ARGV[3] .. q .. ':ready', nowMs, paddedId)
            return 1
        end
        if ARGV[4] ~= '' then
            return requeue(ARGV[7], ARGV[4])
        end
        local all = redis.call('ZRANGE', KEYS[2], 0, -1)
        local count = 0
        for i = 1, #all do
            count = count + requeue(all[i], nil)
        end
        return count
        """;

    public const string ForgetFailed = """
        local function forget(paddedFid, rawFid)
            local fidStr = rawFid or tostring(tonumber(paddedFid))
            local fkey = ARGV[1] .. fidStr
            local q = redis.call('HGET', fkey, 'q')
            if not q then
                redis.call('ZREM', KEYS[1], paddedFid)
                return 0
            end
            redis.call('DEL', fkey)
            redis.call('ZREM', KEYS[1], paddedFid)
            redis.call('SREM', ARGV[2] .. q .. ':failed', paddedFid)
            return 1
        end
        if ARGV[3] ~= '' then
            return forget(ARGV[4], ARGV[3])
        end
        local all = redis.call('ZRANGE', KEYS[1], 0, -1)
        local count = 0
        for i = 1, #all do
            count = count + forget(all[i], nil)
        end
        return count
        """;

    public const string ClearQueue = """
        local readyMembers = redis.call('ZRANGE', KEYS[1], 0, -1)
        local reservedMembers = redis.call('SMEMBERS', KEYS[2])
        local count = 0
        for i = 1, #readyMembers do
            local idStr = tostring(tonumber(readyMembers[i]))
            if redis.call('DEL', ARGV[1] .. idStr) > 0 then
                count = count + 1
            end
        end
        for i = 1, #reservedMembers do
            local padded = reservedMembers[i]
            local idStr = tostring(tonumber(padded))
            redis.call('ZREM', KEYS[4], padded)
            if redis.call('DEL', ARGV[1] .. idStr) > 0 then
                count = count + 1
            end
        end
        redis.call('DEL', KEYS[1], KEYS[2], KEYS[3])
        return count
        """;
}

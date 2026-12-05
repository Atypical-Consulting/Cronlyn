namespace Cronlyn.Redis;

/// <summary>
/// The Lua scripts behind every atomic operation: Redis runs a script as one indivisible command, so no other node sees a half-done change.
/// All keys share the <c>{cronlyn}</c> hash tag, so they live in one slot and the scripts also run on Redis Cluster. Every script gets the
/// prefix <c>{cronlyn}:</c> as <c>KEYS[1]</c> and builds its keys from it: the client routes the script to the node that owns that slot.
/// </summary>
/// <remarks>
/// Layout: <c>job:{id}</c> hash; indexes <c>jobs</c>, <c>jobs:name:{name}</c>, <c>state:{state}</c> (by creation, scored with <c>cs</c>, see <c>RedisJobStorage.CreatedScore</c>), <c>ready:{queue}</c> (<c>ready:{queue}\n{tenant}</c> for a job with a tenant, likewise for <c>sched:</c>; <c>tenants:{queue}</c> scores each tenant with the claim turn that served it last),
/// <c>sched:{queue}</c>, <c>sched</c> (by due time), <c>backlog:{name}\n{queue}</c> (the Enqueued jobs of a name in a queue, by due time) with
/// <c>backlogs</c> (the set of those that are not empty), <c>jobs:tag:{key}:{value}</c> (by creation, like <c>jobs</c>), <c>held:{name}\n{key}</c> (enqueued jobs taken out of <c>ready:{queue}</c> while their
/// concurrency key is at its limit, put back when a job of that key stops running), <c>expiring</c>, <c>finished</c>; running sets per name, per name and key, per recurring job
/// and per node; <c>occ:{key}</c>, <c>idem:{name}\n{key}</c>; <c>attempt:{id}:{n}</c> hashes; <c>logs:{id}</c> lists; <c>node:{id}</c>,
/// <c>rec:{name}</c> hashes. Instants are UTC ticks, stored as strings (exact) and compared as Lua numbers (to about 13 µs).
/// </remarks>
internal static class RedisScripts
{
    internal const string Prefix = "{cronlyn}:";

    // Job states and outcomes as stored (the enum values).
    private const string Prelude = """
        local P = KEYS[1]
        local function nn(v) if v == nil or v == false or v == cjson.null then return nil end return v end
        local function load(id)
          local flat = redis.call('HGETALL', P .. 'job:' .. id)
          if #flat == 0 then return nil end
          local j = {}
          for i = 1, #flat, 2 do j[flat[i]] = flat[i + 1] end
          return j
        end
        local function final(s) return s == '3' or s == '4' or s == '5' or s == '6' or s == '7' end
        -- The suffix of a job's ready:/sched: sets: its queue, and its tenant when it has one (each tenant waits in sets of its own).
        local function lane(queue, tenant) if tenant then return queue .. '\n' .. tenant end return queue end
        local function runningSets(j)
          local sets = { P .. 'running:name:' .. j.name }
          if j.ckey then sets[#sets + 1] = P .. 'running:key:' .. j.name .. '\n' .. j.ckey end
          if j.rec then sets[#sets + 1] = P .. 'running:rec:' .. j.rec end
          if j.node then sets[#sets + 1] = P .. 'node:jobs:' .. j.node end
          return sets
        end
        -- A job of this name and key stops running: its held jobs go back to their queues, to be checked against the limit again.
        local function wake(name, ckey)
          local key = P .. 'held:' .. name .. '\n' .. ckey
          local held = redis.call('ZRANGE', key, 0, -1, 'WITHSCORES')
          for i = 1, #held, 2 do
            local f = redis.call('HMGET', P .. 'job:' .. held[i], 'queue', 'tenant')
            if f[1] then redis.call('ZADD', P .. 'ready:' .. lane(f[1], f[2]), held[i + 1], held[i]) end
          end
          if #held > 0 then redis.call('DEL', key) end
        end
        -- The backlog of a job name in a queue: its Enqueued jobs by due time (held ones included), and the set of non-empty backlogs.
        -- ponytail: jobs already Enqueued when an older version upgrades are missing from it until they leave the state (one pass over state:1 would backfill).
        local function backlog(j) return j.name .. '\n' .. j.queue end
        -- The sorted set of each tag pair (by creation, like jobs), which tag searches read.
        local function tagKeys(j)
          local keys = {}
          if j.tags then for k, v in pairs(cjson.decode(j.tags)) do keys[#keys + 1] = P .. 'jobs:tag:' .. k .. ':' .. v end end
          return keys
        end
        local function tag(id, j) for _, k in ipairs(tagKeys(j)) do redis.call('ZADD', k, j.cs, id) end end
        local function untag(id, j) for _, k in ipairs(tagKeys(j)) do redis.call('ZREM', k, id) end end
        local function unindex(id, j)
          local s = j.state
          redis.call('ZREM', P .. 'state:' .. s, id)
          if s == '0' then
            redis.call('ZREM', P .. 'sched:' .. lane(j.queue, j.tenant), id)
            redis.call('ZREM', P .. 'sched', id)
            redis.call('ZREM', P .. 'expiring', id)
          elseif s == '1' then
            redis.call('ZREM', P .. 'ready:' .. lane(j.queue, j.tenant), id)
            local b = backlog(j)
            redis.call('ZREM', P .. 'backlog:' .. b, id)
            if redis.call('ZCARD', P .. 'backlog:' .. b) == 0 then redis.call('SREM', P .. 'backlogs', b) end
            if j.ckey then redis.call('ZREM', P .. 'held:' .. j.name .. '\n' .. j.ckey, id) end
            redis.call('ZREM', P .. 'expiring', id)
          elseif s == '2' then
            for _, k in ipairs(runningSets(j)) do redis.call('SREM', k, id) end
            if j.ckey then wake(j.name, j.ckey) end
          else
            redis.call('ZREM', P .. 'finished', id)
          end
        end
        local function index(id, j)
          local s = j.state
          redis.call('ZADD', P .. 'state:' .. s, j.cs, id)
          if s == '0' or s == '1' then
            if s == '0' then
              redis.call('ZADD', P .. 'sched:' .. lane(j.queue, j.tenant), j.due, id)
              redis.call('ZADD', P .. 'sched', j.due, id)
            else
              redis.call('ZADD', P .. 'ready:' .. lane(j.queue, j.tenant), j.due, id)
              redis.call('ZADD', P .. 'backlog:' .. backlog(j), j.due, id)
              redis.call('SADD', P .. 'backlogs', backlog(j))
            end
            if j.expires then redis.call('ZADD', P .. 'expiring', j.expires, id) end
          elseif s == '2' then
            for _, k in ipairs(runningSets(j)) do redis.call('SADD', k, id) end
          else
            redis.call('ZADD', P .. 'finished', j.finished, id)
          end
        end
        -- Applies field changes (false deletes a field) and moves the job between indexes.
        local function update(id, j, changes)
          unindex(id, j)
          local set, del = {}, {}
          for k, v in pairs(changes) do
            if v == false then del[#del + 1] = k; j[k] = nil else set[#set + 1] = k; set[#set + 1] = v; j[k] = v end
          end
          if #set > 0 then redis.call('HSET', P .. 'job:' .. id, unpack(set)) end
          if #del > 0 then redis.call('HDEL', P .. 'job:' .. id, unpack(del)) end
          index(id, j)
        end
        local function enqueue(job)
          local occ, idem = nn(job.occ), nn(job.idem)
          if occ then
            local existing = redis.call('GET', P .. 'occ:' .. occ)
            if existing then return { existing, 0 } end
          end
          if idem then
            local key = P .. 'idem:' .. job.name .. '\n' .. idem
            local holder = redis.call('HMGET', key, 'id', 'created')
            if holder[1] and tonumber(holder[2]) >= tonumber(job.ws) and redis.call('EXISTS', P .. 'job:' .. holder[1]) == 1 then
              if not job.debounce then return { holder[1], 0 } end
              -- Debounce: a holder that has not started takes the new payload, due time and tags; one that has started gives the key up.
              local h = load(holder[1])
              if h.state == '0' or h.state == '1' then
                untag(holder[1], h)
                update(holder[1], h, { payload = nn(job.payload) or false, pv = job.pv, due = job.due, state = job.state,
                  expires = nn(job.expires) or false, ckey = nn(job.ckey) or false, tags = job.tags })
                tag(holder[1], h)
                return { holder[1], 0 }
              end
            end
            redis.call('HSET', key, 'id', job.id, 'created', job.created)
          end
          local j = { id = job.id, name = job.name, state = job.state, queue = job.queue, payload = nn(job.payload), pv = job.pv,
            created = job.created, cs = job.cs, due = job.due, expires = nn(job.expires), attempt = '0', budget = '0', cancel = '0',
            idem = idem, occ = occ, rec = nn(job.rec), ckey = nn(job.ckey), tenant = nn(job.tenant), roles = job.roles, meta = job.meta,
            tags = job.tags }
          if j.tenant then
            redis.call('ZADD', P .. 'tenants:' .. j.queue, 'NX', 0, j.tenant)
            redis.call('ZADD', P .. 'tenants:' .. j.queue, 'NX', 0, '')
          end
          if j.state ~= '4' and job.skip and j.rec and redis.call('SCARD', P .. 'running:rec:' .. j.rec) > 0 then j.state = '4' end
          if j.state == '4' then j.finished = j.created end
          local fields = {}
          for k, v in pairs(j) do fields[#fields + 1] = k; fields[#fields + 1] = v end
          redis.call('HSET', P .. 'job:' .. j.id, unpack(fields))
          redis.call('ZADD', P .. 'jobs', j.cs, j.id)
          redis.call('ZADD', P .. 'jobs:name:' .. j.name, j.cs, j.id)
          tag(j.id, j)
          if occ then redis.call('SET', P .. 'occ:' .. occ, j.id) end
          index(j.id, j)
          return { j.id, 1 }
        end
        local function delete(id)
          local j = load(id)
          if not j then return 0 end
          unindex(id, j)
          redis.call('ZREM', P .. 'jobs', id)
          redis.call('ZREM', P .. 'jobs:name:' .. j.name, id)
          untag(id, j)
          if j.occ and redis.call('GET', P .. 'occ:' .. j.occ) == id then redis.call('DEL', P .. 'occ:' .. j.occ) end
          if j.idem then
            local key = P .. 'idem:' .. j.name .. '\n' .. j.idem
            if redis.call('HGET', key, 'id') == id then redis.call('DEL', key) end
          end
          for n = 1, tonumber(j.attempt) do redis.call('DEL', P .. 'attempt:' .. id .. ':' .. n) end
          redis.call('DEL', P .. 'logs:' .. id, P .. 'val:job:' .. id, P .. 'job:' .. id)
          return 1
        end

        """;

    /// <summary>ARGV[1]: the job as JSON. Returns { id, created (0|1) }.</summary>
    public const string Enqueue = Prelude + "return enqueue(cjson.decode(ARGV[1]))";

    /// <summary>
    /// ARGV[1]: the jobs as a JSON array. Checks every id first (a script that fails half-way keeps its writes), then enqueues each in order.
    /// Returns { id1, created1, id2, created2, ... }, or { id } of the first job that already exists or appears twice, with nothing stored.
    /// </summary>
    public const string EnqueueBatch = Prelude + """
        local jobs = cjson.decode(ARGV[1])
        local seen = {}
        for _, job in ipairs(jobs) do
          if seen[job.id] or redis.call('EXISTS', P .. 'job:' .. job.id) == 1 then return { job.id } end
          seen[job.id] = true
        end
        local out = {}
        for _, job in ipairs(jobs) do
          local r = enqueue(job)
          out[#out + 1] = r[1]
          out[#out + 1] = r[2]
        end
        return out
        """;

    /// <summary>ARGV[1]: the request as JSON (with <c>max</c>, the most jobs to claim). Returns the claimed job hashes, in claim order.</summary>
    public const string Acquire = Prelude + """
        local r = cjson.decode(ARGV[1])
        local max = tonumber(r.max)
        local claimed = {}
        local names, roles = {}, {}
        for _, n in ipairs(r.names) do names[n] = true end
        for _, n in ipairs(r.roles) do roles[n] = true end
        local now = tonumber(r.now)
        -- Returns true, or false and whether the only obstacle is the job's concurrency key being at its limit.
        local function allowed(j)
          if not names[j.name] then return false end
          if j.expires and tonumber(j.expires) <= now then return false end
          for _, role in ipairs(cjson.decode(j.roles)) do if not roles[role] then return false end end
          local limit = r.limits[j.name]
          if limit then
            local most, per = nn(limit.max), nn(limit.perKey)
            if most and redis.call('SCARD', P .. 'running:name:' .. j.name) >= most then return false end
            if per and j.ckey and redis.call('SCARD', P .. 'running:key:' .. j.name .. '\n' .. j.ckey) >= per then return false, true end
          end
          return true
        end
        -- Pages through a sorted set by score (only up to max when given).
        local function stream(key, upto)
          local s = { off = 0, i = 1, gone = 0 }
          local function fetch()
            if upto then s.buf = redis.call('ZRANGEBYSCORE', key, '-inf', upto, 'WITHSCORES', 'LIMIT', s.off, 100)
            else s.buf = redis.call('ZRANGE', key, s.off, s.off + 99, 'WITHSCORES') end
            s.i = 1
          end
          fetch()
          function s.peek()
            if s.i > #s.buf then
              if #s.buf < 200 then return nil end
              -- The entries of this page that left the set (claimed or held) shift the next ones down.
              s.off = s.off + 100 - s.gone
              s.gone = 0
              fetch()
              if #s.buf == 0 then return nil end
            end
            return s.buf[s.i], tonumber(s.buf[s.i + 1])
          end
          function s.skip(removed) s.i = s.i + 2; if removed then s.gone = s.gone + 1 end end
          return s
        end
        -- ponytail: jobs held back by roles or a job-wide limit are rescanned on each acquire; only those held back by their key leave the queue.
        -- The ready and scheduled jobs of a queue, of one tenant ('' for the jobs without one).
        local function laneOf(q, t)
          local k = lane(q, t ~= '' and t or nil)
          return { ready = stream(P .. 'ready:' .. k, nil), sched = stream(P .. 'sched:' .. k, r.now), readyKey = P .. 'ready:' .. k }
        end
        -- Claims up to most jobs from a lane; returns how many.
        local function claimFrom(L, most)
          local n = 0
          while n < most and #claimed < max do
            local a, sa = L.ready.peek()
            local b, sb = L.sched.peek()
            local id, from, score
            if a and (not b or sa < sb or (sa == sb and a < b)) then id, from, score = a, L.ready, sa
            elseif b then id, from, score = b, L.sched, sb
            else break end
            local j = load(id)
            local ok, byKey = false, false
            if j then ok, byKey = allowed(j) end
            if ok then
              from.skip(true)
              local attempt = tostring(tonumber(j.attempt) + 1)
              update(id, j, { state = '2', node = r.node, started = r.now, finished = false, attempt = attempt })
              redis.call('HSET', P .. 'attempt:' .. id .. ':' .. attempt, 'number', attempt, 'node', r.node, 'started', r.now, 'counts', '1', 'meta', '{}')
              claimed[#claimed + 1] = redis.call('HGETALL', P .. 'job:' .. id)
              n = n + 1
            elseif byKey and from == L.ready then
              from.skip(true)
              redis.call('ZREM', L.readyKey, id)
              redis.call('ZADD', P .. 'held:' .. j.name .. '\n' .. j.ckey, score, id)
            else
              from.skip(false)
            end
          end
          return n
        end
        for _, q in ipairs(r.queues) do
          local turns = redis.call('ZRANGE', P .. 'tenants:' .. q, 0, -1, 'WITHSCORES')
          if #turns == 0 then
            claimFrom(laneOf(q, ''), max)
          else
            -- Round-robin: one job at a time from the tenant served least recently; a tenant with nothing claimable leaves the round.
            local round, top = {}, 0
            for i = 1, #turns, 2 do
              local turn = tonumber(turns[i + 1])
              round[#round + 1] = { t = turns[i], turn = turn }
              if turn > top then top = turn end
            end
            while #claimed < max and #round > 0 do
              table.sort(round, function(x, y) return x.turn < y.turn or (x.turn == y.turn and x.t < y.t) end)
              local T = round[1]
              T.lane = T.lane or laneOf(q, T.t)
              if claimFrom(T.lane, 1) == 0 then
                table.remove(round, 1)
              else
                top = top + 1
                T.turn = top
                redis.call('ZADD', P .. 'tenants:' .. q, top, T.t)
              end
            end
          end
        end
        return claimed
        """;

    /// <summary>ARGV[1]: the lease and completion as JSON. Returns 1, or 0 when fenced.</summary>
    public const string Complete = Prelude + """
        local c = cjson.decode(ARGV[1])
        local j = load(c.id)
        if not j or j.state ~= '2' or j.node ~= c.node or j.attempt ~= c.attempt then return 0 end
        local changes = { state = c.state, result = nn(c.result) or false, err = nn(c.err) or false, finished = false }
        if final(c.state) then changes.finished = c.finished end
        if nn(c.due) then changes.due = c.due end
        update(c.id, j, changes)
        local ak = P .. 'attempt:' .. c.id .. ':' .. c.attempt
        local fields = { 'finished', c.finished, 'outcome', c.outcome, 'counts', c.counts }
        for _, f in ipairs({ 'extype', 'exmsg', 'exdet', 'err' }) do
          if nn(c[f]) then fields[#fields + 1] = f; fields[#fields + 1] = c[f] end
        end
        if nn(c.meta) then
          local meta = cjson.decode(redis.call('HGET', ak, 'meta') or '{}')
          for k, v in pairs(cjson.decode(c.meta)) do meta[k] = v end
          fields[#fields + 1] = 'meta'; fields[#fields + 1] = cjson.encode(meta)
        end
        redis.call('HSET', ak, unpack(fields))
        for _, f in ipairs(c.follow) do enqueue(f) end
        return 1
        """;

    /// <summary>ARGV: id, now. Returns the <c>CancelResult</c> value.</summary>
    public const string Cancel = Prelude + """
        local j = load(ARGV[1])
        if not j then return 0 end
        if j.state == '0' or j.state == '1' then update(ARGV[1], j, { state = '6', finished = ARGV[2] }); return 1 end
        if j.state == '2' then redis.call('HSET', P .. 'job:' .. ARGV[1], 'cancel', '1'); return 2 end
        return 3
        """;

    /// <summary>ARGV: id, now. Returns 1 when replayed.</summary>
    public const string Replay = Prelude + """
        local j = load(ARGV[1])
        if not j or not (j.state == '4' or j.state == '5' or j.state == '6' or j.state == '7') then return 0 end
        update(ARGV[1], j, { state = '1', due = ARGV[2], budget = j.attempt, err = false, finished = false, cancel = '0', expires = false })
        return 1
        """;

    /// <summary>ARGV: id, due time (empty: unchanged), payload (empty with ARGV[4] '0': unchanged), has payload ('1'/'0'), payload version, now. Returns 1 when changed.</summary>
    public const string UpdatePending = Prelude + """
        local j = load(ARGV[1])
        if not j or not (j.state == '0' or j.state == '1') then return 0 end
        local changes = {}
        if ARGV[2] ~= '' then
          if tonumber(ARGV[2]) > tonumber(ARGV[6]) then changes.state = '0'; changes.due = ARGV[2] else changes.state = '1'; changes.due = ARGV[6] end
        end
        if ARGV[4] == '1' then changes.payload = ARGV[3]; changes.pv = ARGV[5] end
        update(ARGV[1], j, changes)
        return 1
        """;

    /// <summary>ARGV: now. Returns how many jobs moved.</summary>
    public const string Promote = Prelude + """
        local moved = 0
        for _, id in ipairs(redis.call('ZRANGEBYSCORE', P .. 'sched', '-inf', ARGV[1])) do
          local j = load(id)
          if j and j.state == '0' then update(id, j, { state = '1' }); moved = moved + 1 end
        end
        return moved
        """;

    /// <summary>ARGV: now. Returns the expired ids.</summary>
    public const string Expire = Prelude + """
        local expired = {}
        for _, id in ipairs(redis.call('ZRANGEBYSCORE', P .. 'expiring', '-inf', ARGV[1])) do
          local j = load(id)
          if j and (j.state == '0' or j.state == '1') then
            update(id, j, { state = '5', finished = ARGV[1] })
            expired[#expired + 1] = id
          end
        end
        return expired
        """;

    /// <summary>
    /// No ARGV. Returns { name1, queue1, count1, oldest due1, ... }: per non-empty backlog, its size and the due time of its first job. Reads one
    /// sorted set per job name and queue, never the jobs.
    /// </summary>
    public const string Backlog = """
        local P = KEYS[1]
        local out = {}
        for _, b in ipairs(redis.call('SMEMBERS', P .. 'backlogs')) do
          local key = P .. 'backlog:' .. b
          local first = redis.call('ZRANGE', key, 0, 0)[1]
          local due = first and redis.call('HGET', P .. 'job:' .. first, 'due')
          if due then
            local sep = string.find(b, '\n', 1, true)
            out[#out + 1] = string.sub(b, 1, sep - 1)
            out[#out + 1] = string.sub(b, sep + 1)
            out[#out + 1] = redis.call('ZCARD', key)
            out[#out + 1] = due
          end
        end
        return out
        """;

    /// <summary>ARGV: id. Returns 1 when deleted.</summary>
    public const string Delete = Prelude + "return delete(ARGV[1])";

    /// <summary>ARGV: finished before, states as JSON, offset. Returns { deleted, scanned } for one page of 500.</summary>
    public const string Purge = Prelude + """
        local states = {}
        for _, s in ipairs(cjson.decode(ARGV[2])) do states[s] = true end
        local ids = redis.call('ZRANGEBYSCORE', P .. 'finished', '-inf', '(' .. ARGV[1], 'LIMIT', ARGV[3], 500)
        local deleted = 0
        for _, id in ipairs(ids) do
          local j = load(id)
          if j and states[j.state] then deleted = deleted + delete(id) end
        end
        return { deleted, #ids }
        """;

    /// <summary>ARGV: before. Forgets values and counters that expired before it.</summary>
    public const string CollectExpired = Prelude + """
        for _, member in ipairs(redis.call('ZRANGEBYSCORE', P .. 'valexp', '-inf', '(' .. ARGV[1])) do
          local sep = string.find(member, '\n', 1, true)
          redis.call('HDEL', P .. 'val:' .. string.sub(member, 1, sep - 1), string.sub(member, sep + 1))
          redis.call('ZREM', P .. 'valexp', member)
        end
        for _, key in ipairs(redis.call('ZRANGEBYSCORE', P .. 'counterexp', '-inf', '(' .. ARGV[1])) do
          redis.call('DEL', P .. 'counter:' .. key)
          redis.call('ZREM', P .. 'counterexp', key)
        end
        return 0
        """;

    /// <summary>ARGV: node id, roles JSON, now, started (empty: keep or now). Returns the ids of its running jobs with a cancellation request.</summary>
    public const string Heartbeat = Prelude + """
        local key = P .. 'node:' .. ARGV[1]
        redis.call('HSET', key, 'id', ARGV[1], 'roles', ARGV[2], 'status', '0', 'last', ARGV[3])
        if ARGV[5] ~= '' then redis.call('HSET', key, 'queues', ARGV[5]) else redis.call('HDEL', key, 'queues') end
        if ARGV[4] ~= '' then redis.call('HSET', key, 'started', ARGV[4]) else redis.call('HSETNX', key, 'started', ARGV[3]) end
        redis.call('SADD', P .. 'nodes', ARGV[1])
        local out = {}
        for _, id in ipairs(redis.call('SMEMBERS', P .. 'node:jobs:' .. ARGV[1])) do
          if redis.call('HGET', P .. 'job:' .. id, 'cancel') == '1' then out[#out + 1] = id end
        end
        return out
        """;

    /// <summary>ARGV: silent since, now. Returns the released job ids.</summary>
    public const string MarkDead = Prelude + """
        local released = {}
        for _, node in ipairs(redis.call('SMEMBERS', P .. 'nodes')) do
          local key = P .. 'node:' .. node
          local h = redis.call('HMGET', key, 'status', 'last')
          if h[1] == '0' and tonumber(h[2]) < tonumber(ARGV[1]) then
            redis.call('HSET', key, 'status', '2')
            for _, id in ipairs(redis.call('SMEMBERS', P .. 'node:jobs:' .. node)) do
              local j = load(id)
              if j and j.state == '2' and j.node == node then
                local attempt = j.attempt
                update(id, j, { state = '1', due = ARGV[2] })
                redis.call('HSET', P .. 'attempt:' .. id .. ':' .. attempt, 'finished', ARGV[2], 'outcome', '5', 'counts', '0')
                released[#released + 1] = id
              end
            end
          end
        end
        return released
        """;

    /// <summary>ARGV: node id.</summary>
    public const string StopNode = """
        local key = KEYS[1] .. 'node:' .. ARGV[1]
        if redis.call('EXISTS', key) == 1 then redis.call('HSET', key, 'status', '1') end
        return 0
        """;

    /// <summary>ARGV[1]: the seed as JSON. Returns the recurring job hash.</summary>
    public const string Seed = Prelude + """
        local s = cjson.decode(ARGV[1])
        local key = P .. 'rec:' .. s.name
        local tz, payload = nn(s.tz), nn(s.payload)
        local function setOrDel(field, value)
          if value then redis.call('HSET', key, field, value) else redis.call('HDEL', key, field) end
        end
        if redis.call('EXISTS', key) == 0 then
          redis.call('HSET', key, 'name', s.name, 'cron', s.cron, 'codeCron', s.cron, 'paused', '0', 'created', s.now, 'updated', s.now)
          setOrDel('tz', tz); setOrDel('codeTz', tz); setOrDel('payload', payload)
          redis.call('SADD', P .. 'recs', s.name)
        else
          local h = redis.call('HMGET', key, 'codeCron', 'codeTz')
          if nn(h[1]) ~= s.cron or nn(h[2]) ~= tz then
            redis.call('HSET', key, 'cron', s.cron, 'codeCron', s.cron, 'updated', s.now)
            setOrDel('tz', tz); setOrDel('codeTz', tz)
          end
          setOrDel('payload', payload)
        end
        return redis.call('HGETALL', key)
        """;

    /// <summary>ARGV[1]: the update as JSON. Returns 1, or 0 when the job does not exist.</summary>
    public const string UpdateRecurring = Prelude + """
        local u = cjson.decode(ARGV[1])
        local key = P .. 'rec:' .. u.name
        if redis.call('EXISTS', key) == 0 then return 0 end
        if nn(u.cron) then redis.call('HSET', key, 'cron', u.cron) end
        if nn(u.tz) then redis.call('HSET', key, 'tz', u.tz) end
        if nn(u.paused) then redis.call('HSET', key, 'paused', u.paused) end
        if u.paused == '1' then
          redis.call('HSET', key, 'pausedAt', u.now)
          if nn(u.reason) then redis.call('HSET', key, 'reason', u.reason) else redis.call('HDEL', key, 'reason') end
          if nn(u.by) then redis.call('HSET', key, 'pausedBy', u.by) else redis.call('HDEL', key, 'pausedBy') end
        elseif u.paused == '0' then
          redis.call('HDEL', key, 'reason', 'pausedBy', 'pausedAt')
        end
        if nn(u.last) then redis.call('HSET', key, 'last', u.last) end
        redis.call('HSET', key, 'updated', u.now)
        if nn(u.by) then redis.call('HSET', key, 'by', u.by) else redis.call('HDEL', key, 'by') end
        return 1
        """;

    /// <summary>ARGV: name, expected last occurrence (empty: none), occurrence. Returns 1 when advanced.</summary>
    public const string Advance = """
        local key = KEYS[1] .. 'rec:' .. ARGV[1]
        if redis.call('EXISTS', key) == 0 then return 0 end
        local last = redis.call('HGET', key, 'last')
        if (ARGV[2] == '' and not last) or last == ARGV[2] then redis.call('HSET', key, 'last', ARGV[3]); return 1 end
        return 0
        """;

    /// <summary>ARGV: key, delta, expires. Returns the new value.</summary>
    public const string Increment = """
        local value = redis.call('INCRBY', KEYS[1] .. 'counter:' .. ARGV[1], ARGV[2])
        redis.call('ZADD', KEYS[1] .. 'counterexp', ARGV[3], ARGV[1])
        return value
        """;

    /// <summary>ARGV: id, percent.</summary>
    public const string Progress = """
        local key = KEYS[1] .. 'job:' .. ARGV[1]
        if redis.call('EXISTS', key) == 1 then redis.call('HSET', key, 'progress', ARGV[2]) end
        return 0
        """;
}

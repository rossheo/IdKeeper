-- KEYS[1] = AllocatedId ByRequester Set (해당 requester)
-- KEYS[2] = AllocatedId ExpiryIndex ZSET
-- ARGV[1] = entryKeyPrefix ("IdKeeper/AllocatedId/{AllocatedId}/")
-- ARGV[2] = requester
-- ARGV[3] = nowUnixSeconds (재사용 대기 시작 시각)
--
-- 비트맵 비트는 여기서 지우지 않는다. 반납한 프로세스의 시계가 앞서 있었다면 미래 타임스탬프로
-- 이미 발급한 ID가 있어, 노드 ID를 곧바로 넘기면 다음 프로세스가 같은 구간을 다시 지나며 중복
-- ID를 만든다. 대신 ExpiryIndex에 현재 시각으로 넣어 CleanupExpiredJob이 만료된 리스와 똑같이
-- CleanupGracePeriod가 지난 뒤 비트를 지우게 한다(재사용 대기).
--
-- IgnoreExpire=true(영구 ID)는 삭제하지 않고 보존한다.
--
-- AuditLog는 {AuditLog} 해시태그가 달라 이 스크립트와 같은 슬롯에 있다는 보장이 없어
-- (Redis Cluster에서 EVAL은 KEYS가 전부 같은 슬롯이어야 함) 감사 로그 기록은
-- 호출부(AllocatedIdRepository.RemoveAsync)에서 별도로 수행한다.

local byReqKey, expiryKey = KEYS[1], KEYS[2]
local entryPrefix = ARGV[1]
local requester = ARGV[2]
local nowAt = ARGV[3]

local candidateIds = redis.call('SMEMBERS', byReqKey)
local removed = {}

for _, id in ipairs(candidateIds) do
	local hkey = entryPrefix .. id
	if redis.call('HGET', hkey, 'Requester') ~= requester then
		-- 이미 다른 requester에게 넘어간 ID다. 남의 리스를 지우지 않고 인덱스만 정리한다.
		redis.call('SREM', byReqKey, id)
	elseif redis.call('HGET', hkey, 'IgnoreExpire') == '0' then
		redis.call('DEL', hkey)
		redis.call('SREM', byReqKey, id)
		redis.call('ZADD', expiryKey, nowAt, id)
		table.insert(removed, id)
	end
end

return removed

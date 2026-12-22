-- KEYS[1] = AllocatedId ByRequester Set (해당 requester)
-- KEYS[2] = AllocatedId ExpiryIndex ZSET
-- ARGV[1] = entryKeyPrefix ("IdKeeper/AllocatedId/{AllocatedId}/")
-- ARGV[2] = updatedAtUnixSeconds
-- ARGV[3] = expiredAtUnixSeconds
-- ARGV[4] = requester
--
-- 반환: 갱신한 id 목록. 빈 목록은 "리스가 서버에 없다"는 확정 신호다(클라이언트는 즉시 발급 중단).
--
-- AuditLog는 {AuditLog} 해시태그가 달라 이 스크립트와 같은 슬롯에 있다는 보장이 없어
-- (Redis Cluster에서 EVAL은 KEYS가 전부 같은 슬롯이어야 함) 감사 로그 기록은
-- 호출부(AllocatedIdRepository.RenewAsync)에서 별도로 수행한다.

local byReqKey, expiryKey = KEYS[1], KEYS[2]
local entryPrefix = ARGV[1]
local updatedAt = ARGV[2]
local expiredAt = ARGV[3]
local requester = ARGV[4]

local ids = redis.call('SMEMBERS', byReqKey)
if #ids == 0 then
	return {}
end

-- 쓰기 전에 소유권을 전량 검증한다. 엔트리가 없거나 다른 requester 소유라면 그 ID는 이미
-- 회수·재할당됐을 수 있다. 확인 없이 HSET하면 사라진 엔트리를 되살리거나 남의 리스를 연장하고
-- 성공으로 응답해, 두 프로세스가 같은 노드 ID를 계속 쓰게 된다. 하나라도 어긋나면 아무것도
-- 갱신하지 않고 빈 목록을 반환한다. 남은 정상 리스는 만료 후 정리 작업이 회수한다.
local isOwner = true
for _, id in ipairs(ids) do
	if redis.call('HGET', entryPrefix .. id, 'Requester') ~= requester then
		redis.call('SREM', byReqKey, id)
		isOwner = false
	end
end
if not isOwner then
	return {}
end

-- IgnoreExpire=true인 id도 UpdatedAtUtc/ExpiredAtUtc 갱신 대상에 포함(원본 동작 유지).
-- ExpiryIndex는 IgnoreExpire=false인 것만 갱신한다.
for _, id in ipairs(ids) do
	local hkey = entryPrefix .. id
	redis.call('HSET', hkey, 'UpdatedAtUtc', updatedAt, 'ExpiredAtUtc', expiredAt)
	local ignoreExpire = redis.call('HGET', hkey, 'IgnoreExpire')
	if ignoreExpire == '0' then
		redis.call('ZADD', expiryKey, expiredAt, id)
	end
end

return ids

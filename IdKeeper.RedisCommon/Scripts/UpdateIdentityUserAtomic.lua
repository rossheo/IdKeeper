-- KEYS[1] = Identity User Hash
-- KEYS[2] = 새 ByNormalizedUserName 유니크 인덱스
-- KEYS[3] = 새 ByNormalizedEmail 유니크 인덱스
-- KEYS[4] = 기존 ByNormalizedUserName 유니크 인덱스
-- KEYS[5] = 기존 ByNormalizedEmail 유니크 인덱스
-- ARGV[1] = userId
-- ARGV[2] = 읽었을 때의 ConcurrencyStamp
-- ARGV[3] = 새 normalizedUserName (빈 문자열 허용)
-- ARGV[4] = 새 normalizedEmail (빈 문자열 허용)
-- ARGV[5..] = HSET용 필드/값 쌍 (새 ConcurrencyStamp 포함)
--
-- KEYS[4], KEYS[5]는 호출자가 같은 ConcurrencyStamp의 해시에서 읽은 값이므로,
-- 스탬프가 일치하면 기존 인덱스 이름도 그대로임이 보장된다.
--
-- 에러: NOT_FOUND / CONCURRENCY_FAILURE / DUPLICATE_USERNAME / DUPLICATE_EMAIL

local userKey = KEYS[1]
local newUserNameKey, newEmailKey = KEYS[2], KEYS[3]
local oldUserNameKey, oldEmailKey = KEYS[4], KEYS[5]
local userId = ARGV[1]
local expectedStamp = ARGV[2]
local normalizedUserName = ARGV[3]
local normalizedEmail = ARGV[4]

if redis.call('EXISTS', userKey) == 0 then
	return redis.error_reply('NOT_FOUND')
end
if (redis.call('HGET', userKey, 'ConcurrencyStamp') or '') ~= expectedStamp then
	return redis.error_reply('CONCURRENCY_FAILURE')
end

local userNameChanged = newUserNameKey ~= oldUserNameKey
local emailChanged = newEmailKey ~= oldEmailKey

if userNameChanged and normalizedUserName ~= '' and redis.call('EXISTS', newUserNameKey) == 1 then
	return redis.error_reply('DUPLICATE_USERNAME')
end
if emailChanged and normalizedEmail ~= '' and redis.call('EXISTS', newEmailKey) == 1 then
	return redis.error_reply('DUPLICATE_EMAIL')
end

for i = 5, #ARGV, 2 do
	redis.call('HSET', userKey, ARGV[i], ARGV[i + 1])
end

if userNameChanged then
	redis.call('DEL', oldUserNameKey)
	if normalizedUserName ~= '' then
		redis.call('SET', newUserNameKey, userId)
	end
end
if emailChanged then
	redis.call('DEL', oldEmailKey)
	if normalizedEmail ~= '' then
		redis.call('SET', newEmailKey, userId)
	end
end

return 'OK'

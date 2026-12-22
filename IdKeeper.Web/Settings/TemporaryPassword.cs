using System.Security.Cryptography;

namespace IdKeeper.Web.Settings;

/// <summary>관리자가 사용자에게 전달할 임시 비밀번호를 만든다.</summary>
public static class TemporaryPassword
{
	private const Int32 Length = 16;

	// 옮겨 적다 헷갈리는 글자(0/O, 1/l/I)는 뺀다.
	private const string Characters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

	public static string Generate() => RandomNumberGenerator.GetString(Characters, Length);
}

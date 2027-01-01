#include "stdafx.h"
#include "ClientPatchLogin.h"
#include "detours.h"

#include <cstring>
#include <string>

namespace
{
	constexpr DWORD AccountCreateRva = 0x491DE6;
	constexpr size_t RealmCopyOffset = 0x69;
	constexpr size_t MessageDataOffset = 0x404;
	constexpr size_t RealmOffset = 136;
	constexpr size_t RealmLength = 16;
	constexpr size_t PrefixLength = 9; // EA-vNNNN-

	using AccountCreate = bool (__thiscall*)(void* message, const char* account, const char* realm, const char* extra);
	PVOID originalCreate = nullptr;
	std::string loginPatch; // vNNNN followed by newline-delimited realm names.

	bool IsPatchRealm(const char* realm)
	{
		if (!realm)
			return false;
		for (size_t start = 6; start < loginPatch.size();)
		{
			size_t end = loginPatch.find('\n', start);
			if (end == std::string::npos)
				end = loginPatch.size();
			if (loginPatch.compare(start, end - start, realm) == 0)
				return true;
			start = end + 1;
		}
		return false;
	}

	bool __fastcall CreateVersionedLogin(void* message, void*, const char* account, const char* realm, const char* extra)
	{
		if (!reinterpret_cast<AccountCreate>(originalCreate)(message, account, realm, extra))
			return false;
		if (IsPatchRealm(realm))
		{
			// The original builder already copied and padded the 16-byte realm field.
			auto packet = *reinterpret_cast<char**>(static_cast<BYTE*>(message) + MessageDataOffset);
			char* field = packet + RealmOffset;
			std::memmove(field + PrefixLength, field, RealmLength - PrefixLength);
			std::memcpy(field, "EA-", 3);
			std::memcpy(field + 3, loginPatch.data(), 5);
			field[8] = '-';
		}
		return true;
	}
}

void ClientPatchLogin_Install()
{
	const char key[] = "ETERNALABYSS_LOGIN_PATCH";
	DWORD length = GetEnvironmentVariableA(key, nullptr, 0);
	if (length <= 7)
		return;
	loginPatch.resize(length);
	if (GetEnvironmentVariableA(key, &loginPatch[0], length) != length - 1)
		return;
	loginPatch.pop_back();
	if (loginPatch[0] != 'v' || loginPatch[1] < '1' || loginPatch[1] > '9' || loginPatch[5] != '\n')
		return;
	for (size_t i = 2; i < 5; i++)
	{
		if (loginPatch[i] < '0' || loginPatch[i] > '9')
			return;
	}

	auto image = reinterpret_cast<BYTE*>(GetModuleHandleW(nullptr));
	BYTE* create = image + AccountCreateRva;
	// Guard both the entry and the copy of 16 bytes into the 1542 packet at +0x88.
	const BYTE prologue[] = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x18 };
	const BYTE realmCopy[] = { 0x8B, 0x86, 0x04, 0x04, 0x00, 0x00, 0x6A, 0x10, 0xFF,
		0x75, 0xE8, 0x05, 0x88, 0x00, 0x00, 0x00, 0x50, 0xFF, 0xD7 };
	MEMORY_BASIC_INFORMATION region = {};
	if (!VirtualQuery(create, &region, sizeof(region)) || region.AllocationBase != image ||
		region.State != MEM_COMMIT || !(region.Protect & (PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) ||
		(region.Protect & PAGE_GUARD) ||
		create + RealmCopyOffset + sizeof(realmCopy) > static_cast<BYTE*>(region.BaseAddress) + region.RegionSize ||
		std::memcmp(create, prologue, sizeof(prologue)) != 0 ||
		std::memcmp(create + RealmCopyOffset, realmCopy, sizeof(realmCopy)) != 0)
	{
		OutputDebugStringA("[ClientPatchLogin] Unsupported client login builder.\n");
		return;
	}

	originalCreate = create;
	if (DetourTransactionBegin() == NO_ERROR)
	{
		if (DetourUpdateThread(GetCurrentThread()) == NO_ERROR &&
			DetourAttach(&originalCreate, CreateVersionedLogin) == NO_ERROR)
		{
			if (DetourTransactionCommit() == NO_ERROR)
				return;
		}
		else
		{
			DetourTransactionAbort();
		}
	}
	OutputDebugStringA("[ClientPatchLogin] Could not install the login version hook.\n");
}

using Foundation;
using LibationMobile.Services;
using LocalAuthentication;
using System;
using System.Threading.Tasks;

namespace LibationMobile.iOS;

/// <summary>Face ID (or Touch ID), with the phone's passcode if that fails or is not set up.</summary>
public sealed class AppleDeviceOwnerCheck : IDeviceOwnerCheck
{
	public async Task<bool> ConfirmAsync(string reason)
	{
#if DEBUG
		// The simulator has no enrolled face: debug runs may skip it.
		if (Environment.GetEnvironmentVariable("LIBATION_TEST_OWNER") == "1")
			return true;
#endif
		using var context = new LAContext();
		if (!context.CanEvaluatePolicy(LAPolicy.DeviceOwnerAuthentication, out var error))
		{
			Console.WriteLine($"Owner check not available: {error?.LocalizedDescription}");
			return false;
		}
		try
		{
			var (ok, failure) = await context.EvaluatePolicyAsync(LAPolicy.DeviceOwnerAuthentication, reason);
			if (!ok && failure is not null)
				Console.WriteLine($"Owner check: {failure.LocalizedDescription}");
			return ok;
		}
		catch (NSErrorException ex)
		{
			Console.WriteLine($"Owner check failed: {ex.Message}");
			return false;
		}
	}
}

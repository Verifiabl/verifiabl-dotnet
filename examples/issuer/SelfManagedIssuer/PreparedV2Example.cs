using Verifiabl;
using Verifiabl.Client;

// Example: pass an authenticated client and a key loaded from a secrets manager.
internal static class PreparedV2Example
{
    internal static async Task<(BarcodeSvgResult, RegisterAndBuildBarcodeResponse)> IssueAsync(
        IVerifiablClient client, byte[] issuerKey)
    {
        PreparedV2Payslip au = V2Issuance.PrepareAustralian(
            pii: new AustralianPiiFields { EmployeeName = "Example Employee", EmployerName = "Example Software Pty Ltd" },
            payslip: new AustralianPayslipV2
            {
                PeriodStart = new DateOnly(2026, 3, 21),
                PeriodEnd = new DateOnly(2026, 4, 3),
                PaymentDate = new DateOnly(2026, 4, 4),
                Currency = PayslipCurrencies.Aud,
                PayFrequency = AustralianPayFrequencies.Fortnightly,
                EmploymentBasis = AustralianEmploymentBases.FullTime,
                Gross = 4153.85m,
                TaxableGross = 3953.85m,
                Paygw = 911.00m,
                Net = 3077.35m,
                Earnings =
                [
                    AustralianPayslipV2EarningsItem.Ordinary(3738.43m),
                    AustralianPayslipV2EarningsItem.PaidLeave(
                        AustralianPaidLeaveTypes.OtherPaidLeave, 415.42m, units: 7.6m, rate: 54.66m),
                ],
                SalarySacrifice =
                [
                    new AustralianPayslipV2SalarySacrificeItem
                    {
                        Type = AustralianSalarySacrificeTypes.Super,
                        Amount = 200.00m,
                    },
                ],
                Deductions =
                [
                    new AustralianPayslipV2DeductionsItem
                    {
                        Type = AustralianDeductionTypes.OtherPostTax,
                        Amount = 45.50m,
                    },
                ],
                Superannuation =
                [
                    new AustralianPayslipV2SuperannuationItem
                    {
                        ContributionType = AustralianSuperContributionTypes.SuperannuationGuarantee,
                        Amount = 498.46m,
                        Rate = 12m,
                    },
                    new AustralianPayslipV2SuperannuationItem
                    {
                        ContributionType = AustralianSuperContributionTypes.SalarySacrifice,
                        Amount = 200.00m,
                    },
                ],
                Reimbursements = 80.00m,
                YtdGross = 83077.00m,
                YtdPaygw = 18220.00m,
            },
            issuedAt: DateTimeOffset.UtcNow, key: issuerKey);
        // Atomically persist au.Registration and
        // au.BarcodeParts(au.VerifiablReference).EncryptedPii before the request.
        // On restart, replay the same registration and render with the saved ciphertext.
        RegisterNonPiiResponse result = await client.RegisterNonPiiAsync(au.Registration);
        BarcodeParts parts = au.BarcodeParts(result.VerifiablReference);
        BarcodeSvgResult svg = VerifiablBarcode.CreateSvg(parts, new BarcodeSvgOptions { Environment = VerifiablEnvironment.Sandbox });

        PreparedV2Payslip nz = V2Issuance.PrepareNewZealand(
            pii: new NewZealandPiiFields { EmployeeName = "Example Employee", EmployerName = "Example Software Limited" },
            payslip: new NewZealandPayslipV2
            {
                PeriodStart = new DateOnly(2026, 4, 6),
                PeriodEnd = new DateOnly(2026, 4, 19),
                PaymentDate = new DateOnly(2026, 4, 22),
                Currency = PayslipCurrencies.Nzd,
                PayCycle = "Fortnightly",
                TaxCode = "M SL",
                EmploymentType = "Permanent",
                HoursPaid = 80m,
                Gross = 3000.00m,
                Paye = 660.00m,
                Net = 2135.00m,
                Earnings =
                [
                    NewZealandPayslipV2EarningsItem.Ordinary(2850.00m, units: 76m, rate: 37.50m),
                    NewZealandPayslipV2EarningsItem.Overtime(150.00m, units: 4m, rate: 37.50m),
                ],
                StudentLoan = 100.00m,
                KiwisaverEmployeeDeduction = 105.00m,
                KiwisaverEmployeeRate = 3.5m,
                KiwisaverEmployerContribution = 105.00m,
                Esct = 18.37m,
                LeaveBalances = new NewZealandPayslipV2LeaveBalances
                {
                    Annual = new NewZealandPayslipV2LeaveBalancesAnnual
                    {
                        Amount = 4m,
                        Unit = NewZealandLeaveBalanceUnits.Weeks,
                    },
                    Sick = new NewZealandPayslipV2LeaveBalancesSick
                    {
                        Amount = 10m,
                        Unit = NewZealandLeaveBalanceUnits.Days,
                    },
                },
                YtdGross = 3000.00m,
                YtdPaye = 660.00m,
            },
            issuedAt: DateTimeOffset.UtcNow, key: issuerKey);
        // No reference in this request: the API assigns one. Ambiguous failures
        // cannot safely be retried like self-managed registrations.
        RegisterAndBuildBarcodeResponse apiManaged = await client.RegisterAndBuildBarcodeAsync(nz.ApiManagedRegistration);
        // For batches, construct BatchRecord from each prepared.Registration and
        // pair each response reference with that prepared.BarcodeParts(reference).
        return (svg, apiManaged);
    }
}

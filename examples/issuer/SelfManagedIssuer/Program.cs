using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Verifiabl;
using Verifiabl.Client;

return await IssuerExample.RunAsync(args);

internal static class IssuerExample
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly IReadOnlyList<ExamplePayslip> Payslips =
    [
        new(
            "PAY-1001",
            new AustralianPiiFields
            {
                EmployeeName = "Rowan Han",
                Position = "Senior Developer",
                Department = "Engineering",
                EmployerName = "Example Software Pty Ltd",
                EmployerAbn = "12 345 678 901",
                Bsb = "062-000",
                AccountNumber = "****5678",
                AccountName = "R Han",
                Address = new AustralianAddress
                {
                    Lines = ["12 Example St"],
                    Suburb = "Sydney",
                    StateOrTerritory = "NSW",
                    Postcode = "2000",
                },
            },
            new AustralianPayslipV2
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
            }),
        new(
            "PAY-1002",
            new NewZealandPiiFields
            {
                EmployeeName = "Rowan Han",
                IrdNumber = "***-***-***",
                Position = "Senior Developer",
                Department = "Engineering",
                EmployerName = "Example Software Limited",
                AccountNumber = "**-****-*******-**",
                AccountName = "R Han",
                Address = new NewZealandAddress
                {
                    Lines = ["12 Example Street"],
                    Suburb = "Te Aro",
                    City = "Wellington",
                    Postcode = "6011",
                },
            },
            new NewZealandPayslipV2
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
            }),
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            Mode mode = ReadMode(args);
            VerifiablClient? client = mode == Mode.Live ? CreateLiveClient() : null;
            byte[] key = mode == Mode.Offline ? RandomNumberGenerator.GetBytes(32) : ReadLiveKey();
            try
            {
                string outputBase = Path.GetFullPath(
                    OptionalEnvironment("VERIFIABL_EXAMPLE_OUTPUT_DIR") ?? "output");
                string outputRoot = Path.Join(
                    outputBase,
                    $"run-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}");

                IReadOnlyList<ExamplePayslip> payslips = Payslips;
                PreparedPayslip single = Prepare(payslips[0], key);
                List<PreparedPayslip> batch = payslips.Select(payslip => Prepare(payslip, key)).ToList();
                // Persist each prepared registration and matching ciphertext before sending.
                IReadOnlyList<BatchOutcome> outcomes;
                IReadOnlyList<PreparedPayslip> batchToWrite = batch;
                string singleResultReference = single.Prepared.VerifiablReference;
                var batchResultReferences = new Dictionary<string, string>();

                // Persist each fixed registration request and encrypted barcode payload
                // before network access so an ambiguous failure can be retried with the
                // same reference, issued time, non-PII data, IV, and authentication tag.
                string initialRegistration = mode == Mode.Live
                    ? "sandbox-registration-pending"
                    : "offline-only-unregistered";
                await WriteArtifactsAsync(outputRoot, "single", single, initialRegistration);
                foreach (PreparedPayslip record in batchToWrite)
                {
                    await WriteArtifactsAsync(outputRoot, "batch", record, initialRegistration);
                }

                if (mode == Mode.Live)
                {
                    if (client is null)
                    {
                        throw new InvalidOperationException("Live client was not initialized");
                    }

                    RegisterNonPiiResponse singleResult = await client.RegisterNonPiiAsync(single.Prepared.Registration);
                    singleResultReference = singleResult.VerifiablReference;

                    RegisterNonPiiBatchResponse batchResult = await client.RegisterNonPiiBatchAsync(
                        batch.Select(record => new BatchRecord
                        {
                            VerifiablReference = record.Prepared.VerifiablReference,
                            ExternalId = record.Payslip.ExternalId,
                            Schema = record.Prepared.Registration.Schema,
                            IssuedAt = record.Prepared.Registration.IssuedAt,
                            PayslipNonPii = record.Prepared.Registration.PayslipNonPii,
                            EncryptionMetadata = record.Prepared.Registration.EncryptionMetadata,
                        }));

                    var registeredOutcomes = batchResult.Results
                        .Select(result => new
                        {
                            ExternalId = result.ExternalId ?? "unknown",
                            result.VerifiablReference,
                            result.Status,
                            result.Code,
                            result.Detail,
                        })
                        .ToList();
                    outcomes = registeredOutcomes
                        .Select(result => new BatchOutcome(
                            result.ExternalId,
                            result.VerifiablReference,
                            result.Status,
                            result.Code,
                            result.Detail))
                        .ToList();
                    batchToWrite = batch
                        .Where((record, index) =>
                        {
                            BatchRecordResult? result = batchResult.Results.ElementAtOrDefault(index);
                            if (result is null || (result.Status != BatchRecordStatuses.Created
                                && result.Status != BatchRecordStatuses.Duplicate))
                            {
                                return false;
                            }
                            batchResultReferences[record.Prepared.VerifiablReference] = result.VerifiablReference;
                            return true;
                        })
                        .ToList();
                }
                else
                {
                    outcomes = batch.Select(record => new BatchOutcome(
                        record.Payslip.ExternalId,
                        record.Prepared.VerifiablReference,
                        "registration-skipped-offline",
                        null,
                        null)).ToList();
                }

                if (mode == Mode.Live)
                {
                    await WriteArtifactsAsync(outputRoot, "single", single, "sandbox-registered", singleResultReference);
                    foreach (PreparedPayslip record in batchToWrite)
                    {
                        await WriteArtifactsAsync(outputRoot, "batch", record, "sandbox-registered",
                            batchResultReferences[record.Prepared.VerifiablReference]);
                    }
                }

                await WriteJsonAsync(Path.Join(outputRoot, "batch", "outcomes.json"), outcomes);

                Console.WriteLine($"{mode.ToString().ToLowerInvariant()} issuer example completed");
                if (mode == Mode.Offline)
                {
                    Console.WriteLine("Used an in-memory ephemeral key and made no network requests");
                }

                Console.WriteLine($"Generated artifacts under {outputRoot}");
                return 0;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (InvalidOperationException exception)
        {
            return ReportFailure(exception);
        }
        catch (VerifiablException exception)
        {
            return ReportFailure(exception);
        }
        catch (IOException exception)
        {
            return ReportFailure(exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ReportFailure(exception);
        }
        catch (CryptographicException exception)
        {
            return ReportFailure(exception);
        }
    }

    private static int ReportFailure(Exception exception)
    {
        Console.Error.WriteLine($"Issuer example failed: {exception.Message}");
        return 1;
    }

    private static PreparedPayslip Prepare(ExamplePayslip payslip, byte[] key)
    {
        DateTimeOffset issuedAt = DateTimeOffset.UtcNow;
        PreparedV2Payslip prepared = (payslip.Pii, payslip.Payload) switch
        {
            (AustralianPiiFields pii, AustralianPayslipV2 nonPii) =>
                V2Issuance.PrepareAustralian(pii, nonPii, issuedAt, key),
            (NewZealandPiiFields pii, NewZealandPayslipV2 nonPii) =>
                V2Issuance.PrepareNewZealand(pii, nonPii, issuedAt, key),
            _ => throw new InvalidOperationException("Unsupported example payslip"),
        };

        // Atomically persist prepared.Registration and
        // prepared.BarcodeParts(prepared.VerifiablReference).EncryptedPii before sending.
        // After a restart, replay the same registration and render with saved ciphertext.
        return new PreparedPayslip(payslip, prepared);
    }

    private static async Task WriteArtifactsAsync(
        string outputRoot,
        string group,
        PreparedPayslip prepared,
        string registration,
        string? resultReference = null)
    {
        RegisterNonPiiRequest request = prepared.Prepared.Registration;
        BarcodeParts parts = prepared.Prepared.BarcodeParts(resultReference ?? prepared.Prepared.VerifiablReference);
        BarcodeSvgResult badge = VerifiablBarcode.CreateSvg(
            parts,
            new BarcodeSvgOptions { Environment = VerifiablEnvironment.Sandbox });
        string svg = badge.Svg;

        string scanUrl = VerifiablBarcode.BuildScanUrl(
            parts,
            new ScanUrlOptions { Environment = VerifiablEnvironment.Sandbox });

        string xmpPayload = VerifiablBarcode.BuildPayload(
            parts);
        if (badge.Content != scanUrl
            || !scanUrl.Contains("#2.", StringComparison.Ordinal)
            || !xmpPayload.StartsWith("2|", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Generated QR and XMP artifacts do not use the matching v2 contract");
        }

        string directory = Path.Join(outputRoot, group, prepared.Payslip.ExternalId);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Join(directory, "badge.svg"), svg);
        await File.WriteAllTextAsync(Path.Join(directory, "xmp-payload.txt"), $"{xmpPayload}{Environment.NewLine}");
        await WriteJsonAsync(
            Path.Join(directory, "manifest.json"),
            new
            {
                prepared.Payslip.ExternalId,
                VerifiablReference = parts.VerifiablReference,
                Environment = "sandbox",
                Registration = registration,
                RegistrationRequest = new
                {
                    Kind = group,
                    ExternalId = group == "batch" ? prepared.Payslip.ExternalId : null,
                    request.VerifiablReference,
                    request.Schema,
                    request.IssuedAt,
                    // Persist the actual wire fields, not the SDK's typed wrapper:
                    // its internal payload is not serialized as public properties.
                    PayslipNonPii = JsonSerializer.SerializeToElement(
                        prepared.Payslip.Payload,
                        prepared.Payslip.Payload.GetType(),
                        WireJsonOptions),
                    EncryptionMetadataEncoding = "base64",
                    EncryptionMetadata = new
                    {
                        Iv = Convert.ToBase64String(request.EncryptionMetadata.Iv),
                        Tag = Convert.ToBase64String(request.EncryptionMetadata.Tag),
                    },
                },
                BarcodeFormat = "v2",
                Badge = "badge.svg",
                Xmp = new
                {
                    PayloadFile = "xmp-payload.txt",
                    Namespace = VerifiablBarcode.PdfPayloadXmpNamespace,
                    Property = VerifiablBarcode.PdfPayloadXmpProperty,
                },
            });
    }

    private static async Task WriteJsonAsync<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(value, JsonOptions);
        await File.WriteAllTextAsync(path, $"{json}{Environment.NewLine}");
    }

    private static Mode ReadMode(string[] args)
    {
        if (args.Length == 1 && args[0] == "offline")
        {
            return Mode.Offline;
        }

        if (args.Length == 1 && args[0] == "live")
        {
            return Mode.Live;
        }

        throw new InvalidOperationException("Usage: dotnet run -- <offline|live>");
    }

    private static VerifiablClient CreateLiveClient()
    {
        string clientId = Environment.GetEnvironmentVariable("VERIFIABL_CLIENT_ID")?.Trim()
            ?? throw new InvalidOperationException("Set VERIFIABL_CLIENT_ID");
        string clientSecret = Environment.GetEnvironmentVariable("VERIFIABL_CLIENT_SECRET")?.Trim()
            ?? throw new InvalidOperationException("Set VERIFIABL_CLIENT_SECRET");

        if (clientId.Length == 0 || clientSecret.Length == 0)
        {
            throw new InvalidOperationException("Set VERIFIABL_CLIENT_ID and VERIFIABL_CLIENT_SECRET");
        }

        var client = new VerifiablClient(new VerifiablClientOptions
        {
            Environment = VerifiablEnvironment.Sandbox,
            Auth = VerifiablAuth.ClientCredentials(clientId, clientSecret),
        });
        return client;
    }

    private static byte[] ReadLiveKey()
    {
        string encoded = OptionalEnvironment("VERIFIABL_ENCRYPTION_KEY_BASE64")
            ?? throw new InvalidOperationException(
                "Live mode requires VERIFIABL_ENCRYPTION_KEY_BASE64");
        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "VERIFIABL_ENCRYPTION_KEY_BASE64 must be canonical base64",
                exception);
        }

        if (key.Length != 32 || Convert.ToBase64String(key) != encoded)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException(
                "VERIFIABL_ENCRYPTION_KEY_BASE64 must encode exactly 32 bytes");
        }

        return key;
    }

    private static string? OptionalEnvironment(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private enum Mode
    {
        Offline,
        Live,
    }

    private sealed record ExamplePayslip(string ExternalId, object Pii, object Payload);

    private sealed record PreparedPayslip(ExamplePayslip Payslip, PreparedV2Payslip Prepared);

    private sealed record BatchOutcome(
        string ExternalId,
        string VerifiablReference,
        string Status,
        string? Code,
        string? Detail);
}

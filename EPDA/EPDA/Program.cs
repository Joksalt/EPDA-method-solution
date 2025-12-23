using System.Globalization;

namespace EPDA;

record Invoice
(
    long CustNumber,
    long DocId,
    int BaselineCreateDateRaw,
    int DueInDateRaw,
    string ClearDateRaw,
    double TotalOpenAmount,
    int IsOpen
);

record InvoiceResult
(
    long CustNumber,
    long DocId,
    int BaselineCreateDateRaw,
    int DueInDateRaw,
    DateTime? ClearDate,
    double TotalOpenAmount,
    double? ExpectedDelayDays,
    DateTime? ExpectedPaymentDate,
    int EPDA_Days,
    string RiskFlag
);

class Program
{
    static void Main(string[] args)
    {
        // Console.WriteLine("EPDA app started. Press Enter to begin processing...");
        // Console.ReadLine(); // keeps the process alive
        
        // 1. Configure input / output paths
        // You can change these or pass via args if you want
        string baseDir = AppContext.BaseDirectory;
        
        // string inputFileName = args.Length > 0 ? args[0] : "dataset_clean_cust_number_numeric_1k.csv";
        // string inputFileName = args.Length > 0 ? args[0] : "dataset_clean_cust_number_numeric_10k.csv";
        // string inputFileName = args.Length > 0 ? args[0] : "dataset_clean_cust_number_numeric_25k.csv";
        string inputFileName = args.Length > 0 ? args[0] : "dataset_clean_cust_number_numeric.csv";

        string inputPath = Path.Combine(baseDir, inputFileName);
        
        string outputFileName = args.Length > 1 ? args[1] : "EPDA_Results_dotnet.csv";
        string outputPath = Path.Combine(baseDir, outputFileName);
        
        int repeat = 200;

        Console.WriteLine($"Reading input: {inputPath}");

        var invoices = ReadInvoices(inputPath);

        Console.WriteLine($"Loaded {invoices.Count} invoices.");

        for (int i = 0; i < repeat; i++)
        {
            // 2. Compute expected delay per customer (same convention as your PAD flow)
            var expectedDelayByCustomer = ComputeExpectedDelayPerCustomer(invoices);

            Console.WriteLine("Computed ExpectedDelayDays per customer:");
            foreach (var kvp in expectedDelayByCustomer)
            {
                Console.WriteLine($"  Customer {kvp.Key}: {kvp.Value:F2} days");
            }

            // 3. Compute EPDA per invoice
            var results = ComputeEpda(invoices, expectedDelayByCustomer);

            // Only write output on the last iteration (avoid massive I/O)
            if (i == repeat - 1)
            {
                // 4. Write results to CSV
                WriteResults(outputPath, results);
            }
        }
        
        Console.WriteLine($"EPDA results written to: {outputPath}");
    }
    
    static List<Invoice> ReadInvoices(string path)
    {
        var invoices = new List<Invoice>();

        using var reader = new StreamReader(path);
        string? header = reader.ReadLine();

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var cols = line.Split(',');

            if(cols.All(string.IsNullOrEmpty))
                continue;
            
            long custNumber = long.Parse(cols[1]);
            long docId = long.Parse(cols[5]);
            string clearDateRaw = cols[3];              
            int dueInDateRaw = int.Parse(cols[9]);
            int baselineRaw = int.Parse(cols[14]);
            double totalOpenAmount = double.Parse(cols[13], CultureInfo.InvariantCulture);
            int isOpen = int.Parse(cols[17]);

            invoices.Add(new Invoice(
                CustNumber: custNumber,
                DocId: docId,
                BaselineCreateDateRaw: baselineRaw,
                DueInDateRaw: dueInDateRaw,
                ClearDateRaw: clearDateRaw,
                TotalOpenAmount: totalOpenAmount,
                IsOpen: isOpen
            ));
        }

        return invoices;
    }

    // ----------------------------------------------------
    // 2) Compute ExpectedDelayDays per customer
    //
    // Your convention (from PAD):
    //   Delay_i = due_date - clear_date  (days)
    //   ExpectedDelayDays_c = average(Delay_i for that customer's PAID invoices)
    // ----------------------------------------------------
    static Dictionary<long, double> ComputeExpectedDelayPerCustomer(List<Invoice> invoices)
    {
        var delaysByCustomer = new Dictionary<long, List<int>>();

        foreach (var inv in invoices)
        {
            if (inv.IsOpen != 0)
                continue; // only paid invoices

            if (!TryParseClearDate(inv.ClearDateRaw, out var clearDate))
                continue; // no valid clear date

            var dueDate = ParseYyyyMmDd(inv.DueInDateRaw);

            // Same convention as PAD:
            // Delay = due_date - clear_date (positive = paid early, negative = late)
            int delayDays = (int)(dueDate - clearDate).TotalDays;

            if (!delaysByCustomer.TryGetValue(inv.CustNumber, out var list))
            {
                list = new List<int>();
                delaysByCustomer[inv.CustNumber] = list;
            }

            list.Add(delayDays);
        }

        var expected = new Dictionary<long, double>();

        foreach (var (cust, delays) in delaysByCustomer)
        {
            double avg = delays.Average();
            double rounded = Math.Round(avg, 0);
            expected[cust] = rounded;
        }

        // For customers with no paid invoices:
        // we do NOT create any entry here, exactly like the PAD approach
        // → they simply won't exist in ExpectedDT / expectedDelayByCustomer.

        return expected;
    }

    // ----------------------------------------------------
    // 3) Compute EPDA per invoice
    //
    // ExpectedPaymentDate_i = due_date + ExpectedDelayDays_c
    // EPDA_i = ExpectedPaymentDate_i - clear_date (days) if paid
    // If open: EPDA = 0, RiskFlag = "Open"
    // ----------------------------------------------------
    static List<InvoiceResult> ComputeEpda(    List<Invoice> invoices, Dictionary<long, double> expectedDelayByCustomer)
{
    var results = new List<InvoiceResult>();

    foreach (var inv in invoices)
    {
        DateTime? clearDate = TryParseClearDate(inv.ClearDateRaw, out var cdt) ? cdt : (DateTime?)null;
        var dueDate = ParseYyyyMmDd(inv.DueInDateRaw);

        // Look up expected delay for this customer
        double? expectedDelay = null;
        if (expectedDelayByCustomer.TryGetValue(inv.CustNumber, out var ed))
        {
            expectedDelay = ed;
        }

        DateTime? expectedPaymentDate = null;
        if (expectedDelay.HasValue)
        {
            // Same as PAD: ExpectedPaymentDate = due_date + ExpectedDelayDays
            expectedPaymentDate = dueDate.AddDays(expectedDelay.Value);
        }

        int epdaDays = 0;
        string riskFlag;

        if (inv.IsOpen == 0 && clearDate.HasValue && expectedPaymentDate.HasValue)
        {
            // Paid and we have an expectation → compute EPDA
            epdaDays = (int)(expectedPaymentDate.Value - clearDate.Value).TotalDays;

            if (epdaDays > 10)
                riskFlag = "LateOutlier";
            else if (epdaDays < -10)
                riskFlag = "EarlyOutlier";
            else
                riskFlag = "Normal";
        }
        else if (inv.IsOpen == 0 && clearDate.HasValue && !expectedPaymentDate.HasValue)
        {
            // Paid but no expected delay (no paid history for this customer)
            // PAD effectively can't compute EPDA here, so we default to 0 & Normal
            epdaDays = 0;
            riskFlag = "Normal";
        }
        else
        {
            // isOpen == 1 → Open (same as PAD: EPDA = 0, Risk = "Open")
            epdaDays = 0;
            riskFlag = "Open";
            expectedDelay = null;
            expectedPaymentDate = null;
        }

        results.Add(new InvoiceResult(
            CustNumber: inv.CustNumber,
            DocId: inv.DocId,
            BaselineCreateDateRaw: inv.BaselineCreateDateRaw,
            DueInDateRaw: inv.DueInDateRaw,
            ClearDate: clearDate,
            TotalOpenAmount: inv.TotalOpenAmount,
            ExpectedDelayDays: expectedDelay,
            ExpectedPaymentDate: expectedPaymentDate,
            EPDA_Days: epdaDays,
            RiskFlag: riskFlag
        ));
    }

    return results;
}

    // ----------------------------------------------------
    // 4) Write results to CSV
    // ----------------------------------------------------
    static void WriteResults(string path, List<InvoiceResult> results)
    {
        using var writer = new StreamWriter(path);
        // header
        writer.WriteLine("cust_number,doc_id,baseline_create_date,due_in_date,clear_date,total_open_amount,ExpectedDelayDays,ExpectedPaymentDate,EPDA_Days,RiskFlag");

        foreach (var r in results)
        {
            string clearDateStr = r.ClearDate?.ToString("yyyy-MM-dd") ?? "";
            string expectedDelayStr = r.ExpectedDelayDays?.ToString(CultureInfo.InvariantCulture) ?? "";
            string expectedPayStr = r.ExpectedPaymentDate?.ToString("yyyy-MM-dd") ?? "";

            writer.WriteLine(
                $"{r.CustNumber}," +
                $"{r.DocId}," +
                $"{r.BaselineCreateDateRaw}," +
                $"{r.DueInDateRaw}," +
                $"{clearDateStr}," +
                $"{r.TotalOpenAmount.ToString(CultureInfo.InvariantCulture)}," +
                $"{expectedDelayStr}," +
                $"{expectedPayStr}," +
                $"{r.EPDA_Days}," +
                $"{r.RiskFlag}"
            );
        }
    }

    // ----------------------------------------------------
    // Helpers
    // ----------------------------------------------------
    static DateTime ParseYyyyMmDd(int yyyymmdd)
    {
        var s = yyyymmdd.ToString("00000000"); // ensure 8 digits
        return DateTime.ParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture);
    }

    static bool TryParseClearDate(string clearDateRaw, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(clearDateRaw))
            return false;

        // Example format in your file: 2/11/2020 0:00
        // DateTime.TryParse can handle that with current culture
        return DateTime.TryParse(clearDateRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
               || DateTime.TryParse(clearDateRaw, out date);
    }
}
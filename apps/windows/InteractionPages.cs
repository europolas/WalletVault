using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QRCoder;
using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text;
namespace WalletVault;

public partial class MainWindow
{
    private static BitmapSource QrImage(string frame,QRCodeGenerator.ECCLevel correction=QRCodeGenerator.ECCLevel.Q)
    {
        using var generator = new QRCodeGenerator();
        bool compact = frame.StartsWith("WVQ4:", StringComparison.Ordinal);
        byte[]? binary = compact ? Convert.FromBase64String(frame[5..]) : null;
        if (binary != null && (binary.Length > 2953 || binary.Length < 4 || !binary.AsSpan(0, 4).SequenceEqual("WVQ4"u8))) throw new InvalidDataException("Invalid single QR request.");
        using var data = binary == null ? generator.CreateQrCode(frame, correction) : generator.CreateQrCode(binary, QRCodeGenerator.ECCLevel.L);
        using var qr = new PngByteQRCode(data);
        // One source pixel per module; PixelQrImage fits an integer physical scale.
        using var stream = new MemoryStream(qr.GetGraphic(1));
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
    private bool phoneApprovalOpen;
    private VerifyBatchAuthorization? batchAuthorization;
    private double? batchPreviousMinimumHeight;
    private Task<string> ShowQr(JsonObject message) => ShowQr(message, false);

    private async Task<string> ShowQr(JsonObject message, bool pairingCheck)
    {
        activityHub?.LogCode("APPROVAL_PENDING","phone",protectedActivity);
        awaitingPhoneApproval=true;
        operationUsesPhoneApproval=true;
        phoneApprovalClock=Stopwatch.StartNew();
        var frames = message["frames"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        if (testing && Text(message["purpose"]) == "import_key") importTestFrames = frames;
        if (testing && Text(message["purpose"]) == "export_private_key") privateExportTestFrames = frames;
        bool fileMode = Text(message["response_transport"]) == "encrypted_usb_file";
        bool qrEnrollment = fileMode && message["qr_enrollment"]?.GetValue<bool>() == true;
        bool showQr = !fileMode || qrEnrollment;
        bool compactQr = frames.Length == 1 && frames[0].StartsWith("WVQ4:", StringComparison.Ordinal);
        if ((showQr && frames.Length < 1) || frames.Length > 360) throw new InvalidDataException("Invalid QR-frame count.");
        bool response = message["response_expected"]?.GetValue<bool>() ?? true;
        bool pairing = Text(message["purpose"]) == "pair";
        bool confirming = Text(message["purpose"]) == "confirm_pair";
        bool replacing = Text(message["purpose"]) == "replace_phone";
        bool rebinding = Text(message["purpose"]) == "rebind_tpm_records";
        string purpose = Text(message["purpose"]);
        if (pairingCheck && (purpose != "check_pairing_type" || qrEnrollment || (!fileMode && frames.Length != 1)))
            throw new InvalidDataException("Unexpected pairing type request.");
        bool pairingUsb = pairingCheck && fileMode;
        bool pairingQr = pairingCheck && !fileMode;
        bool protectionRecovery = purpose is "switch_to_standard" or "maximum_delay";
        bool recovery = rebinding || protectionRecovery || purpose is "restore_full" or "audit_backup";
        var existingPayment = purpose == "sign" ? paymentWizard : null;
        var existingRecovery = purpose == "restore_full" && restoringFullProfile ? PageHost.Content as WizardFlowPage : null;
        var existingPin = purpose == "change_pin" && PageHost.Content is WizardFlowPage { StableSteps: true } pin ? pin : null;
        var existingWizard = existingPayment ?? existingRecovery ?? existingPin;
        var chosenPhone = fileMode && (existingPin != null || replacing || rebinding) &&
            PageHost.Content is WizardFlowPage { PhoneAction.Content: Button } origin
            ? origin.UsbDevices.SelectedItem as UsbTarget : null;
        if (existingPin != null)
        {
            existingPin.ContainsApproval = true;
            existingPin.SetStepContent(0, null);
            existingPin.SetTransport(fileMode ? "USB files" : "QR", true, fileMode);
            existingPin.UsbDevices.SelectedItem = null;
            existingPin.UsbDevices.IsEnabled = existingPin.Refresh.IsEnabled = existingPin.Manual.IsEnabled = fileMode;
            existingPin.PhoneState.Text = "Waiting for device";
            existingPin.PhoneState.Visibility = Visibility.Collapsed;
        }
        if(existingRecovery?.GetStepContent(Math.Max(0,existingRecovery.PasswordStep)) is StackPanel recoveryForm)
            foreach(var input in recoveryForm.Children.OfType<PasswordBox>()) input.Clear();
        bool requireFileComparison = fileMode && (message["file_comparison_required"]?.GetValue<bool>() ?? (pairing || recovery || replacing));
        bool replacementStarted = fileMode && (replacing || rebinding) &&
            PageHost.Content is WizardFlowPage { PhoneAction.Content: Button };
        if (existingPin == null) FormBody(fileMode ? (pairing ? "Pair phone" : rebinding ? "Re-bind TPM records" : purpose == "audit_backup" ? "Test recovery" : recovery ? "Restore WalletVault" : "Phone authorization") : pairing ? "Pair phone · step 1 of 2" : confirming ? "Pair phone · step 2 of 2" : recovery ? "Restore full WalletVault" : "Phone authorization", fileMode ? "WalletVault transfers files over USB and verifies the response from your offline phone." : confirming ? "Scan the NEW QR on the phone, then compare the codes. No response entry is needed in step 2." : "PC displays QR · offline phone scans · enter the response shown on the phone.");
        if (protectionRecovery)
            Header(purpose == "switch_to_standard" ? "Switch to Standard protection" : "Confirm Maximum protection delay",
                "Authorize with your paired offline phone.");
        var view = new PhoneAuthorization();
        if(recovery)view.ApprovalScroll.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
        if (setupWizardActive) Header("Set up your phone", qrEnrollment ? "Scan each QR part and open the encrypted response file" : fileMode ? "One-time setup · keep USB connected" : "One-time QR enrollment");
        var batch = fileMode && Text(message["purpose"]) == "verify_batch"
            ? new VerifyBatchAuthorization(message["record_count"]?.GetValue<int>() ?? throw new InvalidDataException("Missing batch size."))
            : null;
        var wizard = (WizardFlowPage?)batch ?? existingWizard ?? PhoneApprovalWizard(purpose, fileMode, qrEnrollment, pairingQr);
        if (replacementStarted && wizard != null)
        {
            var started = new Button { Content = "Started", IsEnabled = false };
            started.SetResourceReference(StyleProperty, "Primary");
            AutomationProperties.SetName(started,"Started");
            wizard.SetPhoneStart(started);
        }
        int phoneStep = pairingQr ? 0 : existingRecovery!=null ? Math.Max(0,existingRecovery.PasswordStep)+1 : existingPayment == null ? 1 : 2;
        bool steppedUsb = !pairingUsb && fileMode && !qrEnrollment && wizard != null && batch == null && existingPin == null && existingRecovery == null;
        var usbInstructions = steppedUsb ? new StackPanel() : null;
        var usbProgressText = steppedUsb ? T("Looking for a connected phone…", "Caption") : null;
        if (usbInstructions != null && usbProgressText != null)
        {
            wizard!.ExpandOnlyActiveStep = true;
            usbInstructions.Children.Add(T("1. Connect the phone in File transfer mode and tap Start USB setup in WalletVault.\n2. If Android asks, select Download / WalletVault and grant access.\n3. Wait until the phone opens the approval request.", "Caption"));
            usbProgressText.Margin = new Thickness(0,6,0,0);
            AutomationProperties.SetLiveSetting(usbProgressText,AutomationLiveSetting.Polite);
            usbInstructions.Children.Add(usbProgressText);
        }
        if (existingRecovery != null)
        {
            existingRecovery.ContainsApproval = true;
            existingRecovery.SetTransport(fileMode ? "USB files" : "QR", true, fileMode);
        }
        if (existingPayment != null)
        {
            existingPayment.ContainsApproval = true;
            existingPayment.PasswordStep = 4;
            existingPayment.SetStepContent(0, null);
            existingPayment.SetTransport(fileMode ? "USB files" : "QR", true, fileMode);
        }
        var usbDevices = wizard?.UsbDevices ?? view.UsbDevices;
        var saveRequest = wizard?.SaveRequest ?? view.SaveRequest;
        var openResponse = qrEnrollment ? view.ImportResponse : wizard?.OpenResponse ?? view.ImportResponse;
        var refreshUsb = wizard?.Refresh ?? view.RefreshUsb;
        var approvalHeader = wizard?.WizardHeader ?? view.StandaloneHeader;
        batchAuthorization = batch;
        if (batch != null)
        {
            PageHeading.Visibility = Visibility.Collapsed;
            batchPreviousMinimumHeight = MinHeight;
            batch.PageScroll.ScrollChanged += (_, args) =>
            {
                if (args.ExtentHeightChange == 0 || TextScale.Factor <= 1 || !ReferenceEquals(PageHost.Content, batch)) return;
                var work = WindowWorkArea();
                if (work.IsEmpty || work.Height <= 0) return;
                double natural = WindowFrameHeight() + AppContent.Margin.Top + AppContent.Margin.Bottom
                    + FooterArea.ActualHeight + batch.WizardHeader.ActualHeight + VerticalBlockPanel.Gap + batch.PageScroll.ExtentHeight;
                MinHeight = Math.Max(batchPreviousMinimumHeight ?? 0, Math.Min(work.Height, Math.Ceiling(natural)));
            };
        }
        PageHost.Content = wizard is null ? view : wizard;
        if (wizard != null && batch == null)
        {
            PageHeading.Visibility = Visibility.Collapsed;
            view.UseStackedLayout(wizard.PageScroll);
            if (pairingQr) view.UsePairingScan(wizard.PageScroll);
            foreach (var element in new FrameworkElement[] { view.UsbState, view.FileStatus, view.StepTitle, view.Instructions, view.Cancel })
                element.Visibility = Visibility.Collapsed;
            view.ManualImport.Visibility = Visibility.Collapsed;
            wizard.MoveTo(existingRecovery == null && phoneStep > 0 ? phoneStep - 1 : phoneStep, pairingUsb ? "Action needed" : fileMode ? "Waiting for device" : "Ready to scan");
            if (usbInstructions != null)
            {
                wizard.SetStepContent(phoneStep - 1, usbInstructions);
            }
            if (!fileMode || qrEnrollment || requireFileComparison || paymentApprovalSummary != null) wizard.SetStepContent(phoneStep, view);
        }
        if (wizard == null)
        {
            PageHeading.Visibility = Visibility.Collapsed;
            approvalHeader.Title.Text = PageTitle.Text;
            approvalHeader.Subtitle.Text = PageSubtitle.Text;
            approvalHeader.SetTransport(showQr ? "QR" : "USB files", true);
            approvalHeader.Visibility = Visibility.Visible;
        }
        view.IdentityLabel.Visibility = view.Identity.Visibility = pairing || recovery ? Visibility.Visible : Visibility.Collapsed;
        if (pairing || recovery)
            view.Identity.Text = frames.Length > 0 ? ReadPairIdentity(frames) : FormatPcIdentity(Text(message["desktop_public"]));
        view.StepTitle.Text = purpose == "switch_to_standard" ? "Switch to Standard protection" : purpose == "maximum_delay" ? "Confirm Maximum protection delay" : recovery ? "Recover and pair this phone" : pairing ? "Scan and enter the private response" : confirming ? "First response accepted — confirm the link" : "Check and approve on the phone";
        view.Instructions.Text = recovery ? "Scan ALL QR parts and compare the PC identity on both screens. Enter your 24-word recovery phrase and its ORIGINAL WalletVault PIN on the phone. Android screen-lock authentication is separate. Enter only the generated response groups here, skipping WV3C. The phrase and PIN are never entered on this PC." : pairing
            ? "1. Scan this QR and compare the PC identity.\n2. Set or enter your WalletVault PIN on the phone. Android screen-lock confirmation is separate.\n3. Skip the grey WV3C label and enter only the response groups below. Use A–Z and 2–7; never digits 0, 1, 8 or 9. Characters remain visible for checking; enter privately. The response is not a PIN or wallet seed."
            : confirming ? "On the phone, press Back and scan this NEW confirmation QR. Follow its Android screen-lock and WalletVault PIN steps. Compare the code below with the phone's result. Confirm only when they match. The phone is not yet paired until this step succeeds."
            : "Scan all QR parts, check the action and payment details on the phone, approve with the WalletVault PIN, then enter the entire response. Android screen-lock confirmation protects the hardware factor.";
        if (fileMode)
        {
            view.StepTitle.Text = "Import the phone's encrypted response";
            view.Instructions.Text = "1. Connect USB, enable File transfer (MTP) and press Start USB setup in Android WalletVault. On first setup grant access only to local Download/WalletVault.\n2. Windows selects the only connected MTP phone automatically. If several are listed, select yours.\n3. Complete Android screen-lock verification if prompted, then review the action and enter your separate WalletVault PIN. Record the recovery phrase if first shown.\n4. Only first pairing or new-device recovery needs one file-code comparison. Later paired operations finish verification automatically; the PC password is still required where applicable.\nKeep the phone app open. Manual Save/Open file controls are a fallback.";
        }
        string? approvedSummary=message["transfer_summary"] is JsonObject transferSummary?"Network: Monero\n"+ExchangeFinancialText(transferSummary):paymentApprovalSummary;
        if (Text(message["purpose"]) == "sign" && approvedSummary != null)
        {
            view.PaymentSummary.Visibility = Visibility.Visible;
            view.PaymentSummaryText.Text = approvedSummary;
            foreach(string line in approvedSummary.Split('\n')) {
                int colon=line.IndexOf(':');if(colon<0)continue;
                string label=line[..colon],value=line[(colon+1)..].Trim();
                if(label is "Sender" or "Recipient") {
                    var row=new Grid{Margin=new Thickness(0,4,0,0)};row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                    var input=new TextBox{Text=value,IsReadOnly=true,MinHeight=28,Padding=new Thickness(6,2,6,2),FontWeight=FontWeights.SemiBold,ToolTip=value};System.Windows.Automation.AutomationProperties.SetName(input,label+" address");
                    var copy=Compact(ActionButton("Copy",()=>Clipboard.SetText(value)));copy.MinHeight=28;copy.Padding=new Thickness(6,2,6,2);copy.Margin=new Thickness(4,0,0,0);Grid.SetColumn(copy,1);row.Children.Add(input);row.Children.Add(copy);
                    var caption=T(label,"Caption");caption.Margin=new Thickness(0,4,0,0);view.PaymentFields.Children.Add(caption);view.PaymentFields.Children.Add(row);
                } else {var text=T(label+": "+value);text.FontWeight=FontWeights.SemiBold;if(label=="Fee")text.Margin=new Thickness(0,12,0,0);view.PaymentFields.Children.Add(text);}
            }
            view.Instructions.Text = fileMode
                ? "Compare these details with your paired phone. Connect in File transfer (MTP) mode, press Start USB setup in WalletVault on Android. Select your phone if Windows lists several devices. Approve on the phone to return the encrypted response."
                : "Compare these details with the phone. Approve with your WalletVault PIN, then enter the phone response.";
        }
        if(purpose == "audit_backup") { view.StepTitle.Text="Test recovery";view.Instructions.Text="Compare the PC identity and address on your phone. Enter the recovery words and original PIN on the phone. Check that the response codes match."; }
        if(replacing) { view.StepTitle.Text="Restore replacement phone";view.Instructions.Text="Enter the 24-word WalletVault recovery phrase and its original PIN ONLY on the replacement phone. Compare the PC identity before continuing. Existing wallets and protection are kept. The old phone is not revoked by this recovery.";view.IdentityLabel.Visibility=view.Identity.Visibility=Visibility.Visible;view.Identity.Text=ReadPairIdentity(frames); }
        view.Comparison.Visibility = response ? Visibility.Collapsed : Visibility.Visible;
        view.Comparison.Text = Text(message["comparison_code"]);
        view.Response.Visibility = response && !fileMode ? Visibility.Visible : Visibility.Collapsed;
        if(Text(message["purpose"]) is "app_reset" or "app_reset_commit"){view.StepTitle.Text=Text(message["purpose"])=="app_reset"?"Approve WalletVault reset":"Finish reset on phone";view.Instructions.Text=Text(message["purpose"])=="app_reset"?"Review the reset on your paired phone. Confirm with your WalletVault PIN and Android security. The first approval authorizes deletion on this PC. The final confirmation erases WalletVault data on the phone.":"Scan/receive the final reset request on the same phone. Its app data will be erased; return its final receipt to finish PC cleanup. If delivery is interrupted after approval, Resume approved PC reset can finish PC cleanup.";}
        if(message["server_only"]?.GetValue<bool>()==true)
        {
            view.StepTitle.Text="Approve server profile deletion";
            view.Instructions.Text="Scan the request on the paired phone and approve with its PIN and Android security. The phone keeps its WalletVault data. Windows deletes the working SFTP profile after validating the reply.";
        }
        if(resetEnrolling&&Text(message["purpose"])=="app_reset"){view.StepTitle.Text="Enable lost-phone reset";view.Instructions.Text="Approve enrolling the current phone phrase for deletion-only recovery. No data is removed. Re-enroll after changing the phone PIN or recovery phrase.";}
        if(Text(message["purpose"])=="change_pin"){view.StepTitle.Text="Confirm the phone PIN change";view.Instructions.Text=fileMode?"On the paired phone, enter the old and repeated new PIN, approve Android security, record the new phrase, then confirm completion. USB returns the encrypted receipt automatically. Only this authenticated receipt confirms the new store was saved.":"On the paired phone, enter the old and repeated new PIN, approve Android security and record the new phrase. Choose its confirmation action and enter the FULL completion code here (skip WV3C). This is a PIN-change receipt, not a 12-character payment approval. PIN and words stay on the phone.";}
        view.Response.PayloadLength = message["response_payload_bytes"]?.GetValue<int>() ?? (pairing ? 48 : 80);
        view.Response.Pairing = pairing;
        bool shortResponse = message["response_characters"]?.GetValue<int>() == 12;
        view.Response.ShortCode = shortResponse;
        if (shortResponse)
        {
            view.StepTitle.Text = compactQr ? "Scan one QR and approve" : "Scan QR and enter 12 characters";
            view.Instructions.Text = "Scan with the offline phone. Check the details, approve with your phone PIN, then enter its 12-character response. If scanning stalls, cancel and select USB connection under Security → Pairing type before retrying.";

        }
        if(Text(message["purpose"])=="monero_exchange_images"){
            var exchange=message["exchange"] as JsonObject??throw new InvalidDataException("Missing authenticated Monero disclosure summary.");
            string session=Text(exchange["exchange_session"]),hash=Text(exchange["encrypted_request_hash"]);int count=exchange["output_count"]?.GetValue<int>()??0;
            if(!Guid.TryParse(session,out _)||hash.Length!=64||!hash.All(Uri.IsHexDigit)||count is <1 or >64)throw new InvalidDataException("Invalid Monero disclosure summary.");
            view.StepTitle.Text="Authorize Monero spend-status disclosure";
            view.Instructions.Text="Compare the session and request digest with the phone. This discloses key images for spend-status checking; it does not approve a payment. View and spend keys remain on this disconnected PC.";
            view.PaymentSummary.Visibility=Visibility.Visible;view.PaymentSummaryText.Text=$"Outputs: {count}\nExchange session: {session}\nEncrypted request SHA-256: {hash}";
        }
        if (response && !fileMode)
            responseInputs.Add(view.Response);
        view.Submit.Content = fileMode ? (requireFileComparison ? "Codes match — import response" : "Import response") : response ? "Submit full response" : "Phone confirmed; codes match";
        if (shortResponse && !fileMode) view.Submit.Content = "Submit 12-character response";
        view.Paging.Visibility = frames.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        int index = 0;
        void Draw()
        {
            if (!showQr) return;
            view.Qr.Source = QrImage(frames[index]);
            view.FrameCaption.Text = compactQr ? "" : $"QR {index + 1} of {frames.Length}" +
                (qrEnrollment ? "" : ". Scan all parts on the phone.");
            if (qrEnrollment) view.FitSequence();
        }
        UsbExchange? usb = null;
        CancellationTokenSource? transfer = null;
        DispatcherTimer? deviceRefresh = null;
        RoutedEventHandler? saveRequestHandler = null, openResponseHandler = null, refreshUsbHandler = null;
        SelectionChangedEventHandler? selectionHandler = null;
        bool authorizationClosed = false;
        // Keep the live core approval, request hash and deadline across USB
        // reconnects. A retry only restarts transport.
        HashSet<string>? paymentSlots = fileMode && existingPayment!=null ? [] : null;
        if (fileMode)
        {
            usb = new UsbExchange();
            view.QrButton.Visibility = view.FrameCaption.Visibility = view.Paging.Visibility = Visibility.Collapsed;
            view.FileReturn.Visibility = Visibility.Visible;
            // Hide the QR hint: USB/USB mode requires no camera or optical transfer.
            view.QrHint.Visibility = Visibility.Collapsed;
            view.Submit.IsEnabled = false;
            if (!requireFileComparison)
                view.FileCompared.Visibility = view.FileCode.Visibility = view.Submit.Visibility = Visibility.Collapsed;
            if (setupWizardActive)
            {
                view.IdentityLabel.Visibility = view.Identity.Visibility = Visibility.Collapsed;
                view.StepTitle.Text = pairing ? "Follow the steps on your phone" : "Approve on your phone";
                view.Instructions.Text = pairing ? "Create your WalletVault PIN and save the recovery phrase. Then compare the code below with your phone and confirm the match." : "Enter your existing WalletVault PIN on the phone. Windows will finish setup automatically.";
                view.Submit.Content = "Codes match — finish setup";
                view.Submit.Visibility = Visibility.Collapsed;
                view.FileCompared.Visibility = Visibility.Collapsed;
                view.ManualExport.Visibility = view.ManualImport.Visibility = Visibility.Collapsed;
            }
            if (qrEnrollment)
            {
                if (wizard == null) throw new InvalidDataException("Missing QR enrollment wizard.");
                view.Paging.Visibility = frames.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                wizard.MoveTo(phoneStep, "Ready to scan");
                view.UseQrSequence(wizard, recovery);
                Draw();
            }
            saveRequestHandler = (_, _) =>
            {
                var dialog = new SaveFileDialog { Filter = "WalletVault PC request|*.wvrequest", DefaultExt = ".wvrequest", FileName = "WalletVault-request-" + Guid.NewGuid().ToString("N") + ".wvrequest", OverwritePrompt = true };
                if (dialog.ShowDialog(this) == true)
                    try
                    {
                        File.WriteAllText(dialog.FileName, Text(message["request_file"]), new UTF8Encoding(false));
                        view.FileStatus.Text = "PC request saved. Copy it to your phone and open it in WalletVault.";
                        batch?.RequestSent(manual: true);
                        if (usbProgressText != null) usbProgressText.Text=view.FileStatus.Text;
                        if (pairingUsb || purpose == "verify") wizard?.UpdateActive("Waiting for phone to read the file", true);
                    }
                    catch (IOException)
                    {
                        view.FileStatus.Text = "Could not save the request. Choose another folder.";
                        if (wizard != null) wizard.FailActive(view.FileStatus.Text);
                    }
            };
            saveRequest.Click += saveRequestHandler;
            view.FileCompared.Checked += (_, _) => view.Submit.IsEnabled = view.SelectedResponseFile != null;
            view.FileCompared.Unchecked += (_, _) => view.Submit.IsEnabled = false;


        }
        else
        {
            Draw();
            if (compactQr || pairingQr) view.ShowSingleQr();
        }
        view.ArrangeRequest(deferComparison: fileMode && !qrEnrollment && requireFileComparison);
        if (fileMode && !qrEnrollment && wizard == null) view.UseUsbLayout();
        var carousel = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        if (frames.Length > 1 && showQr)
        {
            void Advance(int delta, bool restart = false)
            {
                bool play = restart || carousel.IsEnabled;
                carousel.Stop();
                index = restart ? 0 : (index + delta + frames.Length) % frames.Length;
                Draw();
                if (play) carousel.Start();
                if (restart && qrEnrollment) view.ShowPlayback(false);
            }
            view.Previous.Click += (_, _) => Advance(-1);
            view.Next.Click += (_, _) => Advance(1);
            view.RestartQr.Click += (_, _) => Advance(0, restart: true);
            view.PauseQr.Click += (_, _) =>
            {
                if (carousel.IsEnabled) carousel.Stop();
                else carousel.Start();
                view.ShowPlayback(!carousel.IsEnabled);
            };
            carousel.Tick += (_, _) => Advance(1);
            carousel.Start();
        }
        var watch = Stopwatch.StartNew();
        long ttl = Math.Clamp(message["remaining_ms"]?.Deserialize<long>() ?? 600000, 1, 600000);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Cancel(bool expired=false){if(completion.TrySetCanceled())operationCancellationCode??=expired?"APPROVAL_EXPIRED":"USER_CANCELLED";}
        bool WatchExpired()
        {
            if (watch.ElapsedMilliseconds < ttl) return false;
            Cancel(expired:true);
            return true;
        }
        bool AcceptUsbResponse(byte[] bytes)
        {
            if (authorizationClosed||completion.Task.IsCompleted||WatchExpired()
                || !view.LoadResponseFile(bytes, Text(message["request_hash"]), requireFileComparison)) return false;
            if (!requireFileComparison)
            {
                view.FileStatus.Text = "Encrypted response received. Verifying the paired phone…";
                batch?.Validating();
                if (batch == null) wizard?.MoveTo(purpose == "change_pin" ? 3 : phoneStep + 1, "Validating reply…", true);
                completion.TrySetResult(JsonSerializer.Serialize(new { response = view.SelectedResponseFile, file_compared = false }));
            }
            else
            {
                if (qrEnrollment && carousel.IsEnabled)
                {
                    carousel.Stop();
                    view.ShowPlayback(true);
                }
                view.FileCode.Visibility = view.Submit.Visibility = Visibility.Visible;
                view.FileCompared.Visibility = setupWizardActive && pairing ? Visibility.Collapsed : Visibility.Visible;
                if (setupWizardActive && pairing) view.ShowSetupComparison();
                if (batch == null) wizard?.MoveTo(phoneStep, "Compare codes");
            }
            return true;
        }
        cancelInteraction = ()=>Cancel();
        if (wizard == null)
        {
            view.Cancel.Click += (_, _) => Cancel();
            approvalHeader.Back.Click += (_, _) => Cancel();
        }
        else
        {
            void CancelWizard()
            {
                if (wizard.CancelOverride is {} requestCancel) requestCancel();
                else CancelOperation();
            }
            if (existingWizard == null)
            {
                wizard.Back.Click += (_, _) => CancelWizard();
            }
            else wizard.CancelOverride = CancelOperation;
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Tick()
        {
            long left = ttl - watch.ElapsedMilliseconds;
            approvalHeader.SetCountdown(left);
            if (left <= 0)
                Cancel(expired:true);
        }
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
        view.Submit.Click += (_, _) =>
        {
            if (watch.ElapsedMilliseconds >= ttl)
            {
                Cancel(expired:true);
                return;
            }
            if (fileMode)
            {
                if (setupWizardActive && pairing && view.SelectedResponseFile != null) view.FileCompared.IsChecked = true;
                if (view.SelectedResponseFile != null && view.FileCompared.IsChecked == true)
                    completion.TrySetResult(JsonSerializer.Serialize(new
                    {
                        response = view.SelectedResponseFile,
                        file_compared = true
                    }));
            }
            else if (response)
            {
                if (!view.Response.TryGetResponse(out var value))
                    return;
                if (pairingQr) wizard?.MoveTo(phoneStep + 1, "Validating reply…", true);
                completion.TrySetResult(JsonSerializer.Serialize(new
                {
                    response = value
                }));
            }
            else
                completion.TrySetResult(JsonSerializer.Serialize(new
                {
                    acknowledged = true
                }));
        };
        if (wizard != null && batch == null && !fileMode) wizard.MoveTo(phoneStep, "Waiting for phone", true);
        if (fileMode)
        {
            openResponseHandler = (_, _) =>
            {
                var dialog = new OpenFileDialog { Filter = "WalletVault phone response|*.wvresponse", CheckFileExists = true, Multiselect = false };
                if (dialog.ShowDialog(this) != true)
                    return;
                try
                {
                    using var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length is < 1 or > 2097152)
                        throw new InvalidDataException();
                    var bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    if (stream.ReadByte() != -1)
                        throw new InvalidDataException();
                    if (AcceptUsbResponse(bytes)) transfer?.Cancel();
                    else if (wizard != null && !completion.Task.IsCompleted)
                        wizard.FailActive("This response file does not match the active request.");
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    if (qrEnrollment)
                    {
                        view.ClearResponseFile();
                        view.FileStatus.Visibility = Visibility.Visible;
                    }
                    view.FileStatus.Text = "Could not read the response file. Select a complete local copy.";
                    if (wizard != null) wizard.FailActive(view.FileStatus.Text);
                }
            };
            openResponse.Click += openResponseHandler;
        }
        if (fileMode && !qrEnrollment)
        {
            var transportBridge = usb ?? throw new InvalidOperationException("USB transport was not initialized.");
            bool discovering = false, paymentRetryPending = false, paymentRetryActive = false;
            void OfferPaymentRetry()
            {
                if(authorizationClosed||completion.Task.IsCompleted||WatchExpired())return;
                paymentRetryPending=true;
                paymentRetryActive=false;
                transfer?.Cancel();
                usbDevices.SelectedItem = null;
                activityHub?.LogCode("PHONE_APPROVAL_INTERRUPTED","phone",protectedActivity);
                wizard!.PhoneState.Text="USB interrupted";
                wizard.MoveTo(phoneStep,"USB interrupted");
                var body=new StackPanel { Tag="form_body" };
                body.Children.Add(T("Reconnect in File transfer mode. Tap Start USB setup on the phone, then select Retry approval. Windows keeps the same request and deadline.","Caption"));
                FinalActionRow(body,ActionButton("Retry approval",()=>{
                    if(!paymentRetryPending||WatchExpired())return;
                    paymentRetryPending=false;
                    paymentRetryActive=true;
                    wizard.PhoneState.Text="Waiting for phone";
                    wizard.MoveTo(phoneStep,"Waiting for phone",true);
                    var waiting = T("On the phone, tap Start USB setup. Windows will resend the same request when the phone is ready.","Caption");
                    AutomationProperties.SetLiveSetting(waiting,AutomationLiveSetting.Polite);
                    wizard.SetStepContent(phoneStep,waiting);
                    _=RefreshDevices();
                },true));
                wizard.SetStepContent(phoneStep,body);
            }
            async Task RefreshDevices()
            {
                if (authorizationClosed || discovering || completion.Task.IsCompleted || paymentRetryPending)
                    return;
                discovering = true;
                try
                {
                    var found = testing && approvalTargetForTest is {} fixtureTarget
                        ? new[] { fixtureTarget }
                        : await transportBridge.Targets(operation!.Token);
                    if (authorizationClosed || completion.Task.IsCompleted || paymentRetryPending)
                        return;
                    var previous = usbDevices.SelectedItem;
                    if (wizard != null) wizard.UsbDevices.SetTargets(found);
                    else view.SetUsbTargets(found);
                    if (usbDevices.SelectedItem != null) return;
                    if (wizard != null) wizard.PhoneState.Text = paymentRetryActive ? "Waiting for phone" : found.Length == 0 ? "No phone found" : "Select device";
                    if (usbProgressText != null) usbProgressText.Text = found.Length > 0
                        ? "Select your phone or USB storage below." : "No phone detected. Check the USB cable and File transfer mode.";
                    if (previous != null) {
                        if(paymentSlots!=null)OfferPaymentRetry();
                        else completion.TrySetException(new PhoneDisconnectedException());
                        return;
                    }
                    if (batch != null) batch.WaitingForDevice(null, lost: previous != null);
                    if (chosenPhone != null)
                    {
                        // Never redirect this request to a different automatically detected phone.
                        usbDevices.SelectedItem = found.FirstOrDefault(t => t.Path == chosenPhone.Path && t.Portable == chosenPhone.Portable);
                        if (usbDevices.SelectedItem == null && wizard != null)
                            wizard.PhoneHint.Text = "Reconnect the selected phone in File transfer mode.";
                        return;
                    }
                    var portable = found.Where(t => t.Portable).Take(2).ToArray();
                    view.UsbState.Text = found.Length > 0 ? "Select your phone or removable USB storage."
                        : "Connect your phone in File transfer (MTP) mode and tap Start USB setup in WalletVault.";
                    usbDevices.SelectedItem = (setupWizardActive && setupPhoneTarget != null
                        ? found.FirstOrDefault(t => t.Path == setupPhoneTarget.Path && t.Portable == setupPhoneTarget.Portable)
                        : null) ?? (portable.Length == 1 ? portable[0] : null)
                        ?? (testing ? approvalTargetForTest : null);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    if (wizard == null && usbDevices.SelectedItem == null)
                    {
                        view.UsbState.Visibility = Visibility.Visible;
                        view.DevicePrompt.Text = "Choose a device";
                    }
                    view.UsbState.Text = "Device discovery unavailable. Use manual file transfer or reconnect the phone in MTP mode.";
                    if (usbProgressText != null) usbProgressText.Text=view.UsbState.Text;
                }
                finally { discovering = false; }
            }
            async Task SendToPhone(UsbTarget target)
            {
                if (authorizationClosed || paymentRetryPending || completion.Task.IsCompleted || WatchExpired()) return;
                view.ClearResponseFile();
                batch?.WaitingForDevice(target.Name);
                if (wizard != null && !paymentRetryActive) wizard.PhoneState.Text = "USB files";
                if (usbProgressText != null)
                {
                    wizard!.MoveTo(phoneStep - 1, "Waiting for phone", true);
                    usbProgressText.Text = "Phone detected. Waiting for Start USB setup and folder access.";
                }
                if (pairingUsb || purpose == "verify") wizard?.MoveTo(phoneStep - 1, "Sending request…", true);
                if (setupWizardActive) setupPhoneTarget = target;
                transfer?.Dispose();
                transfer = CancellationTokenSource.CreateLinkedTokenSource(operation!.Token);
                var token = transfer.Token;
                try
                {
                    var bytes = await transportBridge.Exchange(target, Text(message["request_file"]), new Progress<string>(text => {
                        if (!token.IsCancellationRequested && !completion.Task.IsCompleted && wizard == null)
                            view.FileStatus.Text = text;
                    }), token, expectedResponseHash:Text(message["request_hash"]),
                        requestProgress: wizard == null ? null : new Progress<UsbRequestProgress>(state =>
                        {
                            if (token.IsCancellationRequested || completion.Task.IsCompleted) return;
                            if (paymentRetryActive && state == UsbRequestProgress.Received)
                            {
                                paymentRetryActive = false;
                                wizard.SetStepContent(phoneStep,paymentApprovalSummary!=null ? view : null);
                                wizard.PhoneState.Text="USB files";
                            }
                            if (steppedUsb)
                            {
                                if (state == UsbRequestProgress.Received)
                                    wizard.MoveTo(phoneStep, "Waiting for approval", true);
                                else if (state == UsbRequestProgress.Sent)
                                {
                                    usbProgressText!.Text="Request sent. Waiting for the phone to open it.";
                                    wizard.UpdateActive("Request sent", true);
                                }
                            }
                            else if (pairingUsb || purpose == "verify")
                            {
                                if (state == UsbRequestProgress.Received)
                                    wizard.MoveTo(phoneStep, "Waiting for phone", true);
                                else if (state == UsbRequestProgress.Sent)
                                    wizard.UpdateActive("Waiting for phone to read the request", true);
                            }
                            else if (state == UsbRequestProgress.Sent)
                            {
                                if (batch != null) batch.RequestSent();
                                else wizard.MoveTo(phoneStep, "Waiting for phone", true);
                            }
                        }), recoveryPhraseRetry: !recovery || wizard == null ? null : new Progress<bool>(retry =>
                        {
                            if (token.IsCancellationRequested || completion.Task.IsCompleted) return;
                            wizard.MoveTo(phoneStep, "Waiting for phone", !retry);
                            if (retry)
                                wizard.SetStep(phoneStep, WizardFlowPage.StepState.Failed, "Correct on phone",
                                    description: "Recovery phrase checksum is invalid. Correct the 24 words on your phone to continue this request.");
                        }), paymentSlots:paymentSlots);
                    token.ThrowIfCancellationRequested();
                    if (!AcceptUsbResponse(bytes) && pairingUsb && !completion.Task.IsCompleted)
                        wizard!.FailActive("Invalid USB response. Refresh the device and try again.");
                }
                catch (OperationCanceledException) { }
                catch (PhoneSetupRequiredException error) { phoneSetupMissing = true; completion.TrySetException(error); }
                catch (Exception error) when (error is PhoneWaitChangedException or PhoneApprovalInterruptedException or PhoneDisconnectedException)
                {
                    if(token.IsCancellationRequested)return;
                    if(paymentSlots!=null)OfferPaymentRetry();
                    else completion.TrySetException(error);
                }
                catch (PhoneRecoveryException error) { completion.TrySetException(error); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    if (token.IsCancellationRequested || completion.Task.IsCompleted) return;
                    view.FileStatus.Text = "USB transfer unavailable. Keep WalletVault waiting on the phone, check MTP mode, or use manual files.";
                    if (wizard != null && !token.IsCancellationRequested && !completion.Task.IsCompleted)
                    {
                        wizard.FailActive("USB transfer unavailable. Reconnect in File transfer mode, refresh devices or use manual files.");
                    }
                }
            }
            if (pairingUsb)
            {
                BindPhoneStart(wizard!, SendToPhone, lifetime: operation!.Token, approval: completion.Task);
            }
            else
            {
                refreshUsbHandler = async (_, _) => { usbDevices.SelectedItem = null; await RefreshDevices(); };
                refreshUsb.Click += refreshUsbHandler;
                selectionHandler = async (_, _) =>
                {
                    if (authorizationClosed || paymentRetryPending) return;
                    transfer?.Cancel();
                    if (usbDevices.SelectedItem is UsbTarget target) await SendToPhone(target);
                };
                usbDevices.SelectionChanged += selectionHandler;
                deviceRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                deviceRefresh.Tick += async (_, _) => await RefreshDevices();
                deviceRefresh.Start();
                _ = RefreshDevices();
            }
        }
        phoneApprovalOpen = true;
        using var registration = operation!.Token.Register(() => completion.TrySetCanceled());
        try
        {
            return await completion.Task;
        }
        finally {
            phoneApprovalOpen = false; storageInteraction = Environment.TickCount64;
            authorizationClosed = true; deviceRefresh?.Stop(); transfer?.Cancel(); transfer?.Dispose(); usb?.Dispose();
            if (saveRequestHandler != null) saveRequest.Click -= saveRequestHandler;
            if (openResponseHandler != null) openResponse.Click -= openResponseHandler;
            if (refreshUsbHandler != null) refreshUsb.Click -= refreshUsbHandler;
            if (selectionHandler != null) usbDevices.SelectionChanged -= selectionHandler;
            usbDevices.IsDropDownOpen = false;
            if (pairingUsb)
            {
                wizard!.Manual.IsEnabled = refreshUsb.IsEnabled = usbDevices.IsEnabled = false;
                wizard.ManualCard.Visibility = Visibility.Collapsed;
                if (wizard.PhoneAction.Content is Button start) start.IsEnabled = false;
            }
            if (existingPin == null) usbDevices.SelectedItem = null;
            else
            {
                existingPin.UsbDevices.IsEnabled = refreshUsb.IsEnabled = false;
                existingPin.Manual.IsEnabled = false;
                existingPin.Manual.IsExpanded = false;
                existingPin.ManualCard.Visibility = Visibility.Collapsed;
            }
            if (qrEnrollment) view.EndSequence();
            if (fileMode) view.ClearResponseFile();
            timer.Stop(); carousel.Stop(); view.Response.Clear(); responseInputs.Remove(view.Response); view.Qr.Source = null;
            // The same wizard can continue to PC password entry after this request ends.
            if (wizard != null && batch == null && (existingWizard != null || ReferenceEquals(wizard.GetStepContent(phoneStep), view)))
                wizard.SetStepContent(phoneStep, null);
            if (existingRecovery != null)
            {
                existingRecovery.ContainsApproval = false;
                existingRecovery.SetTransport(null, false, false);
            }
            cancelInteraction = null;
        }
    }
    internal static string UsbFileCode(string text) => string.Join(" ", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].Chunk(4).Select(x => new string(x)));
    private async Task<string> PromptPassword(JsonObject message)
    {
        if (Text(message["field"]).StartsWith("pc_", StringComparison.Ordinal))
            return await PromptPcProtection(message);
        if (standardProtection && paymentWizard != null && Text(message["field"])=="password" && ReferenceEquals(PageHost.Content,paymentWizard))
        {
            paymentWizard.PasswordStep=3;
            return await PromptWizardPassword(paymentWizard,message);
        }
        if(awaitingPhoneApproval&&Text(message["field"])=="password"){activityHub?.LogCode("APPROVAL_ACCEPTED","phone",protectedActivity);if(protectedActivity is {} id&&phoneApprovalClock is {} clock)activityHub?.RecordStage(id,ActivityStage.PhoneApproval,ActivityOutcome.Completed,clock.Elapsed);awaitingPhoneApproval=false;phoneApprovalClock=null;}
        if(Text(message["field"])=="exchange_password")return await PromptExchangePassphrase(message);
        if (batchAuthorization is {} batch && ReferenceEquals(PageHost.Content, batch) && Text(message["field"]) == "password")
            return await PromptBatchPassword(batch, message);
        if (PageHost.Content is WizardFlowPage { ContainsApproval: true } wizard && Text(message["field"]) == "password")
            return await PromptWizardPassword(wizard, message);
        bool replacement = Text(message["field"]) == "new_password";
        var body = FormBody(replacement ? Ui.Get("Ui_InteractionPages_018") : Ui.Get("Ui_InteractionPages_019"), standardProtection
            ? "Your password is used only for the current operation." : Ui.Get("Ui_InteractionPages_020"));
        var password = SecretField(body, replacement ? Ui.Get("Ui_InteractionPages_021") : Ui.Get("Ui_InteractionPages_022"));
        var repeat = replacement ? SecretField(body, Ui.Get("Ui_InteractionPages_023")) : null;
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void CancelPassword(bool expired=false){if(completion.TrySetCanceled())operationCancellationCode??=expired?"APPROVAL_EXPIRED":"USER_CANCELLED";}
        cancelInteraction = ()=>CancelPassword();
        long ttl = Math.Clamp(message["remaining_ms"]?.Deserialize<long>() ?? 1, 1, 600000);
        var watch = Stopwatch.StartNew();
        var countdown = ShowPageCountdown(ttl);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => { var left = ttl - watch.ElapsedMilliseconds; countdown.SetCountdown(left); if (left <= 0) CancelPassword(expired:true); };
        timer.Start();
        var confirm = ActionButton(Ui.Get("Ui_InteractionPages_025"), () => { if (watch.ElapsedMilliseconds >= ttl) { CancelPassword(expired:true); return; } if (repeat == null && password.Password.Length == 0) { Notice("Enter your PC password."); return; } if (repeat != null && (!ValidPcPassword(password.Password) || password.Password != repeat.Password)) { Notice(Ui.Get("Ui_InteractionPages_026")); return; } completion.TrySetResult(JsonSerializer.Serialize(new { password = password.Password })); }, true);
        WizardFlowPage.BindPcPasswordConfirmation(password,confirm,additionalPasswords:repeat==null?[]:[repeat]);
        ActionRow(body,confirm,ActionButton(Ui.Get("Ui_InteractionPages_027"), () => CancelPassword()));
        password.Focus();
        using var registration = operation!.Token.Register(() => CancelPassword());
        try
        {
            return await completion.Task;
        }
        finally { timer.Stop(); PageTitleRow.Children.Remove(countdown); password.Clear(); repeat?.Clear(); cancelInteraction = null; }
    }
    private async Task<string> PromptWizardPassword(WizardFlowPage wizard, JsonObject message)
    {
        var body = new StackPanel { Tag = "form_body" };
        var password = NewSecretInput();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = Stopwatch.StartNew();
        long limit = Math.Clamp(message["remaining_ms"]?.Deserialize<long>() ?? 1, 1, 600000);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Tick()
        {
            long left = limit - watch.ElapsedMilliseconds;
            wizard.SetCountdown(left);
            if (left <= 0 && reply.TrySetCanceled()) operationCancellationCode = "APPROVAL_EXPIRED";
        }
        timer.Tick += (_, _) => Tick();
        int step = wizard.PasswordStep < 0 ? wizard.FinalStep : wizard.PasswordStep;
        bool pinCommitted = lastOperationActionForPinChange;
        if (pinCommitted)
        {
            pinChangeReceiptVerified = true;
            wizard.PhoneState.Text = "Phone approved";
            wizard.CancelOverride = () => _ = RunUiAction(ConfirmPinChangeExit);
        }
        var confirm = ActionButton("Confirm", () =>
        {
            Tick();
            if (reply.Task.IsCompleted || password.Password.Length == 0) return;
            reply.TrySetResult(JsonSerializer.Serialize(new { password = password.Password }));
            wizard.UpdateActive("Verifying…", true);
        }, true);
        WizardFlowPage.BindPcPasswordConfirmation(password, confirm);
        WizardFlowPage.AddPcPasswordRow(body, password, Compact(confirm));
        wizard.SetStepContent(step, body);
        wizard.MoveTo(step, "Action needed");
        if (pinCommitted)
            wizard.SetStep(step, WizardFlowPage.StepState.Active, "Action needed",
                description: "Phone saved the new PIN. Enter your PC password to finish.");
        wizard.UsbDevices.IsEnabled = wizard.Refresh.IsEnabled = wizard.Manual.IsEnabled = false;
        using var cancellation = operation!.Token.Register(() => reply.TrySetCanceled());
        phoneApprovalOpen = true;
        timer.Start();
        Tick();
        // Scroll the entire form into view once the new step has been arranged.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!password.IsVisible || reply.Task.IsCompleted) return;
            password.Focus();
            body.BringIntoView();
            if (step == wizard.FinalStep) wizard.RevealFinalStep();
        }, DispatcherPriority.Loaded);
        try { return await reply.Task; }
        finally { if (pinCommitted) wizard.CancelOverride = null; phoneApprovalOpen = false; storageInteraction = Environment.TickCount64; timer.Stop(); password.Clear(); wizard.SetStepContent(step, null); }
    }

    private const string PinAlreadyChanged = "Your phone already saved the new WalletVault PIN. Use the new PIN and keep the new recovery phrase. Leaving this step keeps the change on the phone and leaves PC confirmation incomplete.";
    private bool lastOperationActionForPinChange, pinChangeReceiptVerified;

    private async Task ConfirmPinChangeExit()
    {
        if (ErrorOverlay.Visibility == Visibility.Visible) return;
        var active = operation;
        if (await ShowConfirmationPrompt("The phone PIN has already changed", PinAlreadyChanged, "Leave confirmation") &&
            active != null && ReferenceEquals(active, operation)) CancelOperation();
    }

    private async Task<string> PromptBatchPassword(VerifyBatchAuthorization view, JsonObject message)
    {
        var watch = Stopwatch.StartNew();
        long limit = Math.Clamp(message["remaining_ms"]?.Deserialize<long>() ?? 1, 1, 600000);
        int confirmed = message["confirmed_count"]?.GetValue<int>() ?? 0;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Cancel(bool expired = false)
        {
            if (reply.TrySetCanceled()) operationCancellationCode ??= expired ? "APPROVAL_EXPIRED" : "USER_CANCELLED";
        }
        void Tick()
        {
            var left = limit - watch.ElapsedMilliseconds;
            view.SetCountdown(left);
            if (left <= 0) Cancel(expired: true);
        }
        async void Submit(object sender, RoutedEventArgs args)
        {
            if (reply.Task.IsCompleted || !view.Confirm.IsEnabled) return;
            if (watch.ElapsedMilliseconds >= limit) { Cancel(expired: true); return; }
            if (!ValidPcPassword(view.Password.Password))
            {
                await ShowErrorPrompt("Check password length", "Enter your current PC password (12 to 1024 UTF-8 bytes).");
                view.Password.Focus();
                return;
            }
            if (reply.TrySetResult(JsonSerializer.Serialize(new { password = view.Password.Password })))
                view.Saving(confirmed);
        }
        cancelInteraction = ()=>Cancel();
        view.Confirm.Click += Submit;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
        using var registration = operation!.Token.Register(() => Cancel());
        try
        {
            view.AskPassword(confirmed);
            if (message["password_rejected"]?.GetValue<bool>() == true)
                await ShowErrorPrompt("PC password not accepted", WizardFlowPage.PcPasswordRejected + " The phone reply is already validated.", view.Password);
            view.Password.Focus();
            return await reply.Task;
        }
        finally
        {
            timer.Stop();
            view.Password.Clear();
            view.Confirm.Click -= Submit;
            cancelInteraction = null;
        }
    }
    private void ShowRecoveryPhrase(int timeoutMs = 10*60*1000)
    {
        var body=FormBody("Show recovery phrase","Complete this action on your phone. Your PIN and recovery phrase are never sent to Windows.");
        if(!paired||!masterPasswordConfigured){body.Children.Add(T("Set your PC password and pair the phone first."));FrameForm(body, LeaveSecurityWizard, new WizardStep("Set up phone protection", "Pair your offline phone in Security."));return;}
        string packet=JsonSerializer.Serialize(new{protocol="WalletVault/PhoneAction/1",action="recovery_phrase"});
        bool usb=FluentTheme.UseUsbFiles;
        var wizard=FrameForm(body,LeaveSecurityWizard,
            new("Prepare to record your phrase", "Have a private place to record the words before proceeding."),
            new("Approve on your phone", "The phone asks for your WalletVault PIN."),
            new("Record the words", "The phone displays the phrase briefly. Record it there and dismiss the screen."));
        wizard.ContainsApproval=true;
        wizard.SetTransport(usb?"USB files":"QR",countdown:usb,manual:false);
        if(!usb)
        {
            body.Children.Add(T("Scan this QR with WalletVault on your paired phone. It opens the recovery phrase utility on the phone."));
            body.Children.Add(new Border{Background=Brushes.White,Padding=new Thickness(12),HorizontalAlignment=HorizontalAlignment.Left,
                Margin=VerticalBlockPanel.Before,Child=new Image{Source=QrImage(packet),Width=240,Height=240}});
            return;
        }
        var state=wizard.PhoneHint;
        var lifetime=new CancellationTokenSource();
        var clock=Stopwatch.StartNew();
        var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        bool started=false;
        var token=lifetime.Token;
        lifetime.CancelAfter(timeoutMs);
        void CancelRecovery()
        {
            if (!token.IsCancellationRequested) lifetime.Cancel();
        }
        cancelInteraction = CancelRecovery;
        wizard.Unloaded += (_, _) =>
        {
            timer.Stop();
            if (cancelInteraction == CancelRecovery) cancelInteraction = null;
            CancelRecovery();
            lifetime.Dispose();
        };
        timer.Tick+=(_,_)=>{
            long remaining=timeoutMs-clock.ElapsedMilliseconds;
            wizard.SetCountdown(remaining);
            if(remaining>0)return;
            timer.Stop();
            CancelRecovery();
            if(!started){
                wizard.FailActive("Session expired. Open Show recovery phrase again to start a new session.");
                wizard.NavigationUnlocked=true;
            }
        };
        wizard.SetCountdown(timeoutMs);timer.Start();

        BindPhoneStart(wizard, async target =>
        {
            try
            {
                started=true;
                wizard.MoveTo(1,"Waiting for phone",true);
                using var exchange=new UsbExchange();
                await exchange.Exchange(target,packet,new Progress<string>(text=>state.Text=text),token,waitForUtilityCompletion:true);
                wizard.MoveTo(3,"Done");
                wizard.NavigationUnlocked=true;
                wizard.HideCountdown();
                timer.Stop();
                state.Text="The phone displayed the recovery phrase.";
            }
            catch(OperationCanceledException)when(token.IsCancellationRequested)
            {
                if(wizard.IsLoaded)wizard.FailActive("Session ended. Open Show recovery phrase again.");
            }
        }, lifetime:token);
    }

    private const string PinSubtitle = "Authorize on your paired offline phone.";

    private void ShowVerifiedPinChange()
    {
        if(!paired||!masterPasswordConfigured)
        {
            var body = FormBody("Change phone PIN", "Set the PC password and pair the phone first.");
            FrameForm(body, LeaveSecurityWizard, new WizardStep("Set up phone protection", "Pair your offline phone in Security."));
            return;
        }
        var host = PageHost;
        var intro = OpenFlow("Change phone PIN", PinSubtitle, LeaveSecurityWizard,
            new("Send request", "Open WalletVault on the paired phone before starting."),
            new("Approve on your phone", "Enter the current PIN and the new PIN twice, then approve Android security."),
            new("Record the new recovery phrase", "Record the words privately on the phone and confirm there."),
            new("Verify the encrypted receipt", "Windows confirms that the new phone store was saved."),
            new("Confirm with PC password", "Enter your current PC password."));
        PageHeading.Visibility = Visibility.Collapsed;
        host.Content = intro;
        Button? qrStart = null;
        async Task ChangePin()
        {
            if (busy) return;
            if (qrStart != null)
            {
                qrStart.IsEnabled = false;
                intro.SetStepContent(intro.ActiveStep, null);
            }
            intro.MoveTo(0, "Starting…", true);
            long epoch = storageEpoch;
            pinChangeReceiptVerified = false;
            lastOperationActionForPinChange = true;
            JsonObject? result;
            try { result = await Run(new(){["action"]="phone_maintenance",["require_pc_confirmation"]=true}, notifyFailure:false); }
            finally { lastOperationActionForPinChange = false; }
            if (epoch != storageEpoch || sftpLocked || !ReferenceEquals(host, PageHost)) return;
            if (lastOperationCancelled)
            {
                LeaveSecurityWizard();
                if (pinChangeReceiptVerified) Notice(PinAlreadyChanged, PromptKind.Warning);
                return;
            }
            var current = host.Content as WizardFlowPage ?? intro;
            if (result?["pin_change_complete"]?.GetValue<bool>() == true && result["phone_receipt_verified"]?.GetValue<bool>() == true)
            {
                current.MoveTo(current.FinalStep + 1, "Done");
                current.ManualCard.Visibility = Visibility.Collapsed;
                current.SetStepContent(current.FinalStep, Compact(ActionButton("Make a backup now", () => Navigate("backups"), true)));
                current.NavigationUnlocked = true;
                current.HideCountdown();

            }
            else
            {
                string reason = lastOperationFailure ?? "No valid completion receipt was received. Check the phone before trying again.";
                current.FailActive(pinChangeReceiptVerified ? reason + " " + PinAlreadyChanged : reason);
                if (pinChangeReceiptVerified) return;
                if (qrStart != null)
                {
                    qrStart.Content = "Retry";
                    AutomationProperties.SetName(qrStart, "Retry");
                    qrStart.IsEnabled = true;
                    current.SetStepContent(current.ActiveStep, qrStart);
                }
            }
        }
        if (intro.PhoneCard.Visibility == Visibility.Visible)
            BindPhoneStart(intro, _ => ChangePin());
        else
        {
            qrStart = Compact(AsyncButton("Start", ChangePin, true));
            qrStart.Loaded += (_, _) => { if (qrStart.IsEnabled) qrStart.Focus(); };
            intro.SetStepContent(0, qrStart);
        }
        intro.MoveTo(0, intro.PhoneCard.Visibility == Visibility.Visible ? "Action needed" : "Ready");
        HoldWizardNavigation(intro);
        // The Security tile loses focus when removed. Start and Refresh can
        // both be disabled during USB discovery, but Back is always available.
        intro.Loaded += (_, _) =>
        {
            if (ReferenceEquals(host.Content, intro) && !intro.IsKeyboardFocusWithin)
                intro.Back.Focus();
        };
    }
}

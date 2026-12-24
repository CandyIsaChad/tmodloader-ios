#import "steam_ui.h"
#import "coreclr_host.h"
#import "hud_overlay.h"
#import "jit_probe.h"

#import <CoreImage/CoreImage.h>
#import <QuartzCore/QuartzCore.h>
#import <UIKit/UIKit.h>

@interface TMLSteamManagerViewController : UIViewController <UITableViewDataSource, UITableViewDelegate, UITextFieldDelegate>
@property (nonatomic, strong) UISegmentedControl *tabsControl;
@property (nonatomic, strong) UIView *tabSetupView;
@property (nonatomic, strong) UIView *tabSteamView;
@property (nonatomic, strong) UIView *tabWorkshopView;
@property (nonatomic, strong) UIView *tabInstalledView;
@property (nonatomic, strong) UIView *tabPs5SyncView;
@property (nonatomic, strong) UITextField *ps5HostField;
@property (nonatomic, strong) UITextField *ps5PortField;

/* Setup tab labels & buttons */
@property (nonatomic, strong) UILabel *coreClrStatusLabel;
@property (nonatomic, strong) UIButton *bootCoreClrButton;
@property (nonatomic, strong) UILabel *setupSteamStatusLabel;
@property (nonatomic, strong) UILabel *tmlStatusLabel;
@property (nonatomic, strong) UIButton *downloadTmlButton;
@property (nonatomic, strong) UILabel *terrariaStatusLabel;
@property (nonatomic, strong) UIButton *downloadTerrariaButton;
@property (nonatomic, strong) UILabel *setupModsStatusLabel;
@property (nonatomic, strong) UIButton *launchTmlButton;

/* Steam tab controls */
@property (nonatomic, strong) UILabel *steamAuthLabel;
@property (nonatomic, strong) UIImageView *qrImageView;
@property (nonatomic, strong) UILabel *qrHintLabel;
@property (nonatomic, strong) UIButton *qrCopyButton;
@property (nonatomic, copy) NSString *currentQrUrl;
@property (nonatomic, strong) UITextField *usernameField;
@property (nonatomic, strong) UITextField *passwordField;
@property (nonatomic, strong) UISwitch *rememberSwitch;

/* Workshop tab controls */
@property (nonatomic, strong) UITextField *searchField;
@property (nonatomic, strong) UITextField *directIdField;
@property (nonatomic, strong) UITableView *workshopTable;
@property (nonatomic, copy) NSArray<NSDictionary *> *searchResults;

/* Installed tab controls */
@property (nonatomic, strong) UILabel *installedHeaderLabel;
@property (nonatomic, strong) UITableView *installedTable;
@property (nonatomic, copy) NSArray<NSDictionary *> *installedMods;

/* Bottom progress & log controls */
@property (nonatomic, strong) UILabel *progressLabel;
@property (nonatomic, strong) UIProgressView *progressView;
@property (nonatomic, strong) UIButton *cancelButton;
@property (nonatomic, strong) UITextView *logView;
@property (nonatomic, strong) NSMutableString *logBuffer;

@property (nonatomic, assign) BOOL loggedOn;
@property (nonatomic, assign) BOOL isBusy;
@property (nonatomic, assign) BOOL tmlReady;
@property (nonatomic, assign) BOOL terrariaReady;

- (void)handleManagedEvent:(NSString *)eventType payload:(NSDictionary *)payload;
- (void)presentPromptWithTitle:(NSString *)title message:(NSString *)message requestId:(int)requestId;
- (void)handleBootFinished:(BOOL)ok;
@end

typedef void (*steam_ui_launch_cb)(void);

static __weak TMLSteamManagerViewController *g_activeSteamVC = nil;
static CIContext *g_ciContext = nil;
static steam_ui_launch_cb g_launch_cb = NULL;

static void send_steam_json_command(NSString *cmd, NSDictionary *args) {
    NSError *err = nil;
    NSData *jsonData = args
        ? [NSJSONSerialization dataWithJSONObject:args options:0 error:&err]
        : [@"{}" dataUsingEncoding:NSUTF8StringEncoding];
    NSString *jsonStr = jsonData
        ? [[NSString alloc] initWithData:jsonData encoding:NSUTF8StringEncoding]
        : @"{}";
    coreclr_host_steam_command(cmd.UTF8String, jsonStr.UTF8String);
}

static void on_steam_event_c(const char *event_type, const char *json_payload) {
    TMLSteamManagerViewController *vc = g_activeSteamVC;
    if (!vc || !event_type || !json_payload) {
        return;
    }
    NSString *type = [NSString stringWithUTF8String:event_type] ?: @"";
    NSData *data = [NSData dataWithBytes:json_payload length:strlen(json_payload)];
    NSError *err = nil;
    id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:&err];
    if (![parsed isKindOfClass:[NSDictionary class]]) {
        return;
    }
    [vc handleManagedEvent:type payload:(NSDictionary *)parsed];
}

static void on_steam_prompt_c(const char *title, const char *message, int request_id) {
    TMLSteamManagerViewController *vc = g_activeSteamVC;
    if (!vc) {
        return;
    }
    NSString *t = title ? [NSString stringWithUTF8String:title] : @"Input Required";
    NSString *m = message ? [NSString stringWithUTF8String:message] : @"";
    [vc presentPromptWithTitle:t message:m requestId:request_id];
}

static void on_steam_boot_done(bool ok) {
    TMLSteamManagerViewController *vc = g_activeSteamVC;
    if (!vc) {
        return;
    }
    [vc handleBootFinished:ok];
}

@implementation TMLSteamManagerViewController

- (void)viewDidLoad {
    [super viewDidLoad];
    g_activeSteamVC = self;
    self.logBuffer = [NSMutableString string];
    self.searchResults = @[];
    self.installedMods = @[];
    self.view.backgroundColor = [UIColor colorWithRed:0.06 green:0.08 blue:0.12 alpha:1.0];

    self.title = @"Steam & tModLoader Setup";
    UINavigationBarAppearance *navApp = [[UINavigationBarAppearance alloc] init];
    [navApp configureWithOpaqueBackground];
    navApp.backgroundColor = [UIColor colorWithRed:0.08 green:0.10 blue:0.16 alpha:1.0];
    navApp.titleTextAttributes = @{ NSForegroundColorAttributeName: [UIColor whiteColor] };
    self.navigationController.navigationBar.standardAppearance = navApp;
    self.navigationController.navigationBar.scrollEdgeAppearance = navApp;
    self.navigationController.navigationBar.tintColor = [UIColor colorWithRed:0.45 green:0.88 blue:1.0 alpha:1.0];

    self.navigationItem.leftBarButtonItem = [[UIBarButtonItem alloc] initWithTitle:@"Refresh"
                                                                               style:UIBarButtonItemStylePlain
                                                                              target:self
                                                                              action:@selector(handleRefreshStatus)];
    self.navigationItem.rightBarButtonItem = [[UIBarButtonItem alloc] initWithBarButtonSystemItem:UIBarButtonSystemItemDone
                                                                                           target:self
                                                                                           action:@selector(handleDismiss)];

    UITapGestureRecognizer *dismissTap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(dismissKeyboard)];
    dismissTap.cancelsTouchesInView = NO;
    [self.view addGestureRecognizer:dismissTap];

    [self buildLayout];
    coreclr_host_set_steam_callbacks(&on_steam_event_c, &on_steam_prompt_c);
    [self appendLog:@"[UI] Initializing CoreCLR + SteamBridge..."];
    [self triggerBootAndInit];
}

- (void)dealloc {
    if (g_activeSteamVC == self) {
        coreclr_host_set_steam_callbacks(NULL, NULL);
        g_activeSteamVC = nil;
    }
}

#pragma mark - UI Helpers

- (UILabel *)makeLabelWithText:(NSString *)text font:(UIFont *)font color:(UIColor *)color {
    UILabel *lbl = [[UILabel alloc] init];
    lbl.translatesAutoresizingMaskIntoConstraints = NO;
    lbl.text = text;
    lbl.font = font;
    lbl.textColor = color;
    lbl.numberOfLines = 0;
    return lbl;
}

- (UIButton *)makeButtonWithTitle:(NSString *)title color:(UIColor *)color action:(SEL)sel {
    UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
    btn.translatesAutoresizingMaskIntoConstraints = NO;
    [btn setTitle:title forState:UIControlStateNormal];
    [btn setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
    [btn setTitleColor:[UIColor colorWithWhite:0.55 alpha:1.0] forState:UIControlStateDisabled];
    btn.titleLabel.font = [UIFont systemFontOfSize:13.5 weight:UIFontWeightSemibold];
    btn.backgroundColor = color;
    btn.layer.cornerRadius = 8.0;
    btn.contentEdgeInsets = UIEdgeInsetsMake(9.0, 12.0, 9.0, 12.0);
    [btn addTarget:self action:sel forControlEvents:UIControlEventTouchUpInside];
    return btn;
}

- (UITextField *)makeTextFieldWithPlaceholder:(NSString *)placeholder secure:(BOOL)secure {
    UITextField *tf = [[UITextField alloc] init];
    tf.translatesAutoresizingMaskIntoConstraints = NO;
    tf.backgroundColor = [UIColor colorWithRed:0.11 green:0.14 blue:0.21 alpha:1.0];
    tf.textColor = [UIColor whiteColor];
    tf.attributedPlaceholder = [[NSAttributedString alloc] initWithString:placeholder
                                                               attributes:@{ NSForegroundColorAttributeName: [UIColor colorWithWhite:0.55 alpha:1.0] }];
    tf.font = [UIFont systemFontOfSize:14.0];
    tf.layer.cornerRadius = 8.0;
    tf.layer.borderWidth = 1.0;
    tf.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.14].CGColor;
    tf.autocapitalizationType = UITextAutocapitalizationTypeNone;
    tf.autocorrectionType = UITextAutocorrectionTypeNo;
    tf.spellCheckingType = UITextSpellCheckingTypeNo;
    tf.secureTextEntry = secure;
    tf.clearButtonMode = UITextFieldViewModeWhileEditing;
    tf.delegate = self;
    UIView *pad = [[UIView alloc] initWithFrame:CGRectMake(0, 0, 10, 10)];
    tf.leftView = pad;
    tf.leftViewMode = UITextFieldViewModeAlways;
    [tf.heightAnchor constraintEqualToConstant:38.0].active = YES;
    return tf;
}

- (UIView *)makeCardView {
    UIView *card = [[UIView alloc] init];
    card.translatesAutoresizingMaskIntoConstraints = NO;
    card.backgroundColor = [UIColor colorWithRed:0.09 green:0.12 blue:0.18 alpha:1.0];
    card.layer.cornerRadius = 12.0;
    card.layer.borderWidth = 1.0;
    card.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.10].CGColor;
    return card;
}

- (UIView *)makeSetupRowWithTitle:(NSString *)title
                      statusLabel:(UILabel *__strong *)outStatus
                           button:(UIButton *)button {
    UIView *card = [self makeCardView];
    UILabel *titleLbl = [self makeLabelWithText:title
                                           font:[UIFont systemFontOfSize:14.0 weight:UIFontWeightBold]
                                          color:[UIColor colorWithRed:0.45 green:0.88 blue:1.0 alpha:1.0]];
    UILabel *statusLbl = [self makeLabelWithText:@"Checking..."
                                            font:[UIFont monospacedSystemFontOfSize:12.5 weight:UIFontWeightRegular]
                                           color:[UIColor colorWithWhite:0.86 alpha:1.0]];
    *outStatus = statusLbl;

    UIStackView *leftCol = [[UIStackView alloc] initWithArrangedSubviews:@[titleLbl, statusLbl]];
    leftCol.translatesAutoresizingMaskIntoConstraints = NO;
    leftCol.axis = UILayoutConstraintAxisVertical;
    leftCol.spacing = 4.0;

    UIStackView *row = [[UIStackView alloc] initWithArrangedSubviews:@[leftCol, button]];
    row.translatesAutoresizingMaskIntoConstraints = NO;
    row.axis = UILayoutConstraintAxisHorizontal;
    row.alignment = UIStackViewAlignmentCenter;
    row.spacing = 12.0;
    [button setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];
    [button setContentCompressionResistancePriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];

    [card addSubview:row];
    [NSLayoutConstraint activateConstraints:@[
        [row.topAnchor constraintEqualToAnchor:card.topAnchor constant:12.0],
        [row.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:14.0],
        [row.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-14.0],
        [row.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-12.0]
    ]];
    return card;
}

- (void)buildLayout {
    UILayoutGuide *safe = self.view.safeAreaLayoutGuide;

    self.tabsControl = [[UISegmentedControl alloc] initWithItems:@[@"Setup", @"Steam", @"Workshop", @"Installed", @"PS5 Sync"]];
    self.tabsControl.translatesAutoresizingMaskIntoConstraints = NO;
    self.tabsControl.selectedSegmentIndex = 0;
    self.tabsControl.backgroundColor = [UIColor colorWithRed:0.12 green:0.15 blue:0.22 alpha:1.0];
    self.tabsControl.selectedSegmentTintColor = [UIColor colorWithRed:0.18 green:0.48 blue:0.72 alpha:1.0];
    [self.tabsControl setTitleTextAttributes:@{ NSForegroundColorAttributeName: [UIColor lightGrayColor] } forState:UIControlStateNormal];
    [self.tabsControl setTitleTextAttributes:@{ NSForegroundColorAttributeName: [UIColor whiteColor] } forState:UIControlStateSelected];
    [self.tabsControl addTarget:self action:@selector(handleTabChanged:) forControlEvents:UIControlEventValueChanged];
    [self.view addSubview:self.tabsControl];

    UIView *contentHost = [[UIView alloc] init];
    contentHost.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:contentHost];

    /* Bottom Progress + Log bar */
    UIView *bottomBar = [self makeCardView];
    [self.view addSubview:bottomBar];

    self.progressLabel = [self makeLabelWithText:@"Idle"
                                            font:[UIFont monospacedSystemFontOfSize:12.0 weight:UIFontWeightMedium]
                                           color:[UIColor colorWithWhite:0.90 alpha:1.0]];
    self.progressLabel.numberOfLines = 1;
    self.progressLabel.lineBreakMode = NSLineBreakByTruncatingMiddle;

    self.cancelButton = [self makeButtonWithTitle:@"Cancel"
                                            color:[UIColor colorWithRed:0.62 green:0.22 blue:0.22 alpha:1.0]
                                           action:@selector(handleCancel)];
    self.cancelButton.enabled = NO;
    self.cancelButton.alpha = 0.5;
    [self.cancelButton setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];

    UIStackView *progTopRow = [[UIStackView alloc] initWithArrangedSubviews:@[self.progressLabel, self.cancelButton]];
    progTopRow.translatesAutoresizingMaskIntoConstraints = NO;
    progTopRow.axis = UILayoutConstraintAxisHorizontal;
    progTopRow.alignment = UIStackViewAlignmentCenter;
    progTopRow.spacing = 8.0;

    self.progressView = [[UIProgressView alloc] initWithProgressViewStyle:UIProgressViewStyleDefault];
    self.progressView.translatesAutoresizingMaskIntoConstraints = NO;
    self.progressView.progress = 0.0f;
    self.progressView.progressTintColor = [UIColor colorWithRed:0.30 green:0.85 blue:0.65 alpha:1.0];
    self.progressView.trackTintColor = [UIColor colorWithWhite:0.20 alpha:1.0];

    self.logView = [[UITextView alloc] init];
    self.logView.translatesAutoresizingMaskIntoConstraints = NO;
    self.logView.editable = NO;
    self.logView.selectable = YES;
    self.logView.backgroundColor = [UIColor colorWithRed:0.03 green:0.04 blue:0.06 alpha:1.0];
    self.logView.textColor = [UIColor colorWithRed:0.84 green:0.95 blue:0.86 alpha:1.0];
    self.logView.font = [UIFont monospacedSystemFontOfSize:11.5 weight:UIFontWeightRegular];
    self.logView.layer.cornerRadius = 8.0;

    [bottomBar addSubview:progTopRow];
    [bottomBar addSubview:self.progressView];
    [bottomBar addSubview:self.logView];

    [NSLayoutConstraint activateConstraints:@[
        [self.tabsControl.topAnchor constraintEqualToAnchor:safe.topAnchor constant:10.0],
        [self.tabsControl.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:14.0],
        [self.tabsControl.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-14.0],

        [contentHost.topAnchor constraintEqualToAnchor:self.tabsControl.bottomAnchor constant:10.0],
        [contentHost.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:14.0],
        [contentHost.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-14.0],
        [contentHost.bottomAnchor constraintEqualToAnchor:bottomBar.topAnchor constant:-10.0],

        [bottomBar.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:14.0],
        [bottomBar.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-14.0],
        [bottomBar.bottomAnchor constraintEqualToAnchor:safe.bottomAnchor constant:-10.0],

        [progTopRow.topAnchor constraintEqualToAnchor:bottomBar.topAnchor constant:10.0],
        [progTopRow.leadingAnchor constraintEqualToAnchor:bottomBar.leadingAnchor constant:12.0],
        [progTopRow.trailingAnchor constraintEqualToAnchor:bottomBar.trailingAnchor constant:-12.0],

        [self.progressView.topAnchor constraintEqualToAnchor:progTopRow.bottomAnchor constant:6.0],
        [self.progressView.leadingAnchor constraintEqualToAnchor:bottomBar.leadingAnchor constant:12.0],
        [self.progressView.trailingAnchor constraintEqualToAnchor:bottomBar.trailingAnchor constant:-12.0],

        [self.logView.topAnchor constraintEqualToAnchor:self.progressView.bottomAnchor constant:8.0],
        [self.logView.leadingAnchor constraintEqualToAnchor:bottomBar.leadingAnchor constant:12.0],
        [self.logView.trailingAnchor constraintEqualToAnchor:bottomBar.trailingAnchor constant:-12.0],
        [self.logView.bottomAnchor constraintEqualToAnchor:bottomBar.bottomAnchor constant:-10.0],
        [self.logView.heightAnchor constraintEqualToConstant:105.0]
    ]];

    [self buildSetupTabIn:contentHost];
    [self buildSteamTabIn:contentHost];
    [self buildWorkshopTabIn:contentHost];
    [self buildInstalledTabIn:contentHost];
    [self buildPs5SyncTabIn:contentHost];
    [self updateVisibleTab];
}

- (void)pinChild:(UIView *)child toHost:(UIView *)host {
    child.translatesAutoresizingMaskIntoConstraints = NO;
    [host addSubview:child];
    [NSLayoutConstraint activateConstraints:@[
        [child.topAnchor constraintEqualToAnchor:host.topAnchor],
        [child.leadingAnchor constraintEqualToAnchor:host.leadingAnchor],
        [child.trailingAnchor constraintEqualToAnchor:host.trailingAnchor],
        [child.bottomAnchor constraintEqualToAnchor:host.bottomAnchor]
    ]];
}

- (void)buildSetupTabIn:(UIView *)host {
    UIScrollView *scroll = [[UIScrollView alloc] init];
    self.tabSetupView = scroll;
    [self pinChild:scroll toHost:host];

    self.bootCoreClrButton = [self makeButtonWithTitle:@"Boot CoreCLR"
                                                 color:[UIColor colorWithRed:0.12 green:0.48 blue:0.65 alpha:1.0]
                                                action:@selector(triggerBootAndInit)];
    UILabel *coreLbl = nil;
    UIView *coreCard = [self makeSetupRowWithTitle:@"1. CoreCLR + JIT26 Runtime"
                                       statusLabel:&coreLbl
                                            button:self.bootCoreClrButton];
    self.coreClrStatusLabel = coreLbl;

    UIButton *goSteamBtn = [self makeButtonWithTitle:@"Open Steam Sign-In"
                                               color:[UIColor colorWithRed:0.20 green:0.38 blue:0.65 alpha:1.0]
                                              action:@selector(handleGoToSteamTab)];
    UILabel *steamLbl = nil;
    UIView *steamCard = [self makeSetupRowWithTitle:@"2. Steam Account (SteamKit2)"
                                        statusLabel:&steamLbl
                                             button:goSteamBtn];
    self.setupSteamStatusLabel = steamLbl;

    self.downloadTmlButton = [self makeButtonWithTitle:@"Download tModLoader 1.4.5"
                                                 color:[UIColor colorWithRed:0.18 green:0.52 blue:0.36 alpha:1.0]
                                                action:@selector(handleDownloadTml)];
    UILabel *tmlLbl = nil;
    UIView *tmlCard = [self makeSetupRowWithTitle:@"3. Official tModLoader 1.4.5 Assemblies"
                                      statusLabel:&tmlLbl
                                           button:self.downloadTmlButton];
    self.tmlStatusLabel = tmlLbl;

    self.downloadTerrariaButton = [self makeButtonWithTitle:@"Download Terraria Content"
                                                      color:[UIColor colorWithRed:0.55 green:0.36 blue:0.16 alpha:1.0]
                                                     action:@selector(handleDownloadTerraria)];
    UILabel *terrLbl = nil;
    UIView *terrCard = [self makeSetupRowWithTitle:@"4. PC Terraria Content/ (AppID 105600)"
                                       statusLabel:&terrLbl
                                            button:self.downloadTerrariaButton];
    self.terrariaStatusLabel = terrLbl;

    UIButton *goWorkshopBtn = [self makeButtonWithTitle:@"Browse Workshop"
                                                  color:[UIColor colorWithRed:0.46 green:0.30 blue:0.68 alpha:1.0]
                                                 action:@selector(handleGoToWorkshopTab)];
    UILabel *modsLbl = nil;
    UIView *modsCard = [self makeSetupRowWithTitle:@"5. Workshop Mods (.tmod)"
                                       statusLabel:&modsLbl
                                            button:goWorkshopBtn];
    self.setupModsStatusLabel = modsLbl;

    self.launchTmlButton = [self makeButtonWithTitle:@"Launch tModLoader 1.4.5"
                                               color:[UIColor colorWithRed:0.12 green:0.68 blue:0.34 alpha:1.0]
                                              action:@selector(handleLaunchTmlButton)];
    self.launchTmlButton.titleLabel.font = [UIFont systemFontOfSize:16.0 weight:UIFontWeightBold];
    self.launchTmlButton.enabled = NO;
    self.launchTmlButton.alpha = 0.45;
    [self.launchTmlButton.heightAnchor constraintEqualToConstant:46.0].active = YES;

    UIStackView *stack = [[UIStackView alloc] initWithArrangedSubviews:@[
        coreCard, steamCard, tmlCard, terrCard, modsCard, self.launchTmlButton
    ]];
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    stack.axis = UILayoutConstraintAxisVertical;
    stack.spacing = 10.0;
    [scroll addSubview:stack];

    [NSLayoutConstraint activateConstraints:@[
        [stack.topAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.topAnchor],
        [stack.leadingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.leadingAnchor],
        [stack.trailingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.trailingAnchor],
        [stack.bottomAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.bottomAnchor],
        [stack.widthAnchor constraintEqualToAnchor:scroll.frameLayoutGuide.widthAnchor]
    ]];
}

- (void)buildSteamTabIn:(UIView *)host {
    UIScrollView *scroll = [[UIScrollView alloc] init];
    self.tabSteamView = scroll;
    [self pinChild:scroll toHost:host];

    self.steamAuthLabel = [self makeLabelWithText:@"Status: Waiting for CoreCLR..."
                                             font:[UIFont monospacedSystemFontOfSize:13.0 weight:UIFontWeightBold]
                                            color:[UIColor colorWithRed:0.45 green:0.88 blue:1.0 alpha:1.0]];

    /* QR Card */
    UIView *qrCard = [self makeCardView];
    UILabel *qrTitle = [self makeLabelWithText:@"Sign in with Steam Mobile QR"
                                          font:[UIFont systemFontOfSize:14.0 weight:UIFontWeightBold]
                                         color:[UIColor whiteColor]];

    UIView *qrWhiteFrame = [[UIView alloc] init];
    qrWhiteFrame.translatesAutoresizingMaskIntoConstraints = NO;
    qrWhiteFrame.backgroundColor = [UIColor whiteColor];
    qrWhiteFrame.layer.cornerRadius = 10.0;

    self.qrImageView = [[UIImageView alloc] init];
    self.qrImageView.translatesAutoresizingMaskIntoConstraints = NO;
    self.qrImageView.contentMode = UIViewContentModeScaleAspectFit;
    self.qrImageView.backgroundColor = [UIColor whiteColor];
    [qrWhiteFrame addSubview:self.qrImageView];

    self.qrHintLabel = [self makeLabelWithText:@"Tap 'Generate QR Code' and scan with Steam Mobile App."
                                          font:[UIFont systemFontOfSize:12.5]
                                         color:[UIColor colorWithWhite:0.78 alpha:1.0]];

    UIButton *genQrBtn = [self makeButtonWithTitle:@"Generate QR Code"
                                             color:[UIColor colorWithRed:0.18 green:0.48 blue:0.72 alpha:1.0]
                                            action:@selector(handleGenerateQr)];
    self.qrCopyButton = [self makeButtonWithTitle:@"Copy QR Link"
                                            color:[UIColor colorWithRed:0.32 green:0.34 blue:0.44 alpha:1.0]
                                           action:@selector(handleCopyQr)];
    self.qrCopyButton.enabled = NO;
    self.qrCopyButton.alpha = 0.5;

    UIStackView *qrButtons = [[UIStackView alloc] initWithArrangedSubviews:@[genQrBtn, self.qrCopyButton]];
    qrButtons.translatesAutoresizingMaskIntoConstraints = NO;
    qrButtons.axis = UILayoutConstraintAxisHorizontal;
    qrButtons.spacing = 8.0;

    UIStackView *qrRightCol = [[UIStackView alloc] initWithArrangedSubviews:@[qrTitle, self.qrHintLabel, qrButtons]];
    qrRightCol.translatesAutoresizingMaskIntoConstraints = NO;
    qrRightCol.axis = UILayoutConstraintAxisVertical;
    qrRightCol.spacing = 10.0;
    qrRightCol.alignment = UIStackViewAlignmentLeading;

    UIStackView *qrRow = [[UIStackView alloc] initWithArrangedSubviews:@[qrWhiteFrame, qrRightCol]];
    qrRow.translatesAutoresizingMaskIntoConstraints = NO;
    qrRow.axis = UILayoutConstraintAxisHorizontal;
    qrRow.spacing = 14.0;
    qrRow.alignment = UIStackViewAlignmentCenter;
    [qrCard addSubview:qrRow];

    [NSLayoutConstraint activateConstraints:@[
        [self.qrImageView.topAnchor constraintEqualToAnchor:qrWhiteFrame.topAnchor constant:8.0],
        [self.qrImageView.leadingAnchor constraintEqualToAnchor:qrWhiteFrame.leadingAnchor constant:8.0],
        [self.qrImageView.trailingAnchor constraintEqualToAnchor:qrWhiteFrame.trailingAnchor constant:-8.0],
        [self.qrImageView.bottomAnchor constraintEqualToAnchor:qrWhiteFrame.bottomAnchor constant:-8.0],
        [self.qrImageView.widthAnchor constraintEqualToConstant:156.0],
        [self.qrImageView.heightAnchor constraintEqualToConstant:156.0],

        [qrRow.topAnchor constraintEqualToAnchor:qrCard.topAnchor constant:12.0],
        [qrRow.leadingAnchor constraintEqualToAnchor:qrCard.leadingAnchor constant:14.0],
        [qrRow.trailingAnchor constraintEqualToAnchor:qrCard.trailingAnchor constant:-14.0],
        [qrRow.bottomAnchor constraintEqualToAnchor:qrCard.bottomAnchor constant:-12.0]
    ]];

    /* Credentials Card */
    UIView *credCard = [self makeCardView];
    UILabel *credTitle = [self makeLabelWithText:@"Or Sign In with Steam Credentials + Steam Guard"
                                            font:[UIFont systemFontOfSize:14.0 weight:UIFontWeightBold]
                                           color:[UIColor whiteColor]];
    self.usernameField = [self makeTextFieldWithPlaceholder:@"Steam username" secure:NO];
    self.passwordField = [self makeTextFieldWithPlaceholder:@"Steam password" secure:YES];

    UILabel *remLabel = [self makeLabelWithText:@"Remember session token on device"
                                           font:[UIFont systemFontOfSize:13.0]
                                          color:[UIColor colorWithWhite:0.86 alpha:1.0]];
    self.rememberSwitch = [[UISwitch alloc] init];
    self.rememberSwitch.on = YES;
    UIStackView *remRow = [[UIStackView alloc] initWithArrangedSubviews:@[remLabel, self.rememberSwitch]];
    remRow.axis = UILayoutConstraintAxisHorizontal;
    remRow.alignment = UIStackViewAlignmentCenter;

    UIButton *signInBtn = [self makeButtonWithTitle:@"Sign In"
                                              color:[UIColor colorWithRed:0.18 green:0.52 blue:0.36 alpha:1.0]
                                             action:@selector(handleSignInCredentials)];
    UIButton *signOutBtn = [self makeButtonWithTitle:@"Sign Out"
                                               color:[UIColor colorWithRed:0.55 green:0.24 blue:0.26 alpha:1.0]
                                              action:@selector(handleSignOut)];
    UIStackView *credButtons = [[UIStackView alloc] initWithArrangedSubviews:@[signInBtn, signOutBtn]];
    credButtons.axis = UILayoutConstraintAxisHorizontal;
    credButtons.spacing = 10.0;
    credButtons.distribution = UIStackViewDistributionFillEqually;

    UIStackView *credStack = [[UIStackView alloc] initWithArrangedSubviews:@[
        credTitle, self.usernameField, self.passwordField, remRow, credButtons
    ]];
    credStack.translatesAutoresizingMaskIntoConstraints = NO;
    credStack.axis = UILayoutConstraintAxisVertical;
    credStack.spacing = 10.0;
    [credCard addSubview:credStack];

    [NSLayoutConstraint activateConstraints:@[
        [credStack.topAnchor constraintEqualToAnchor:credCard.topAnchor constant:12.0],
        [credStack.leadingAnchor constraintEqualToAnchor:credCard.leadingAnchor constant:14.0],
        [credStack.trailingAnchor constraintEqualToAnchor:credCard.trailingAnchor constant:-14.0],
        [credStack.bottomAnchor constraintEqualToAnchor:credCard.bottomAnchor constant:-12.0]
    ]];

    UIStackView *rootStack = [[UIStackView alloc] initWithArrangedSubviews:@[
        self.steamAuthLabel, qrCard, credCard
    ]];
    rootStack.translatesAutoresizingMaskIntoConstraints = NO;
    rootStack.axis = UILayoutConstraintAxisVertical;
    rootStack.spacing = 10.0;
    [scroll addSubview:rootStack];

    [NSLayoutConstraint activateConstraints:@[
        [rootStack.topAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.topAnchor],
        [rootStack.leadingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.leadingAnchor],
        [rootStack.trailingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.trailingAnchor],
        [rootStack.bottomAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.bottomAnchor],
        [rootStack.widthAnchor constraintEqualToAnchor:scroll.frameLayoutGuide.widthAnchor]
    ]];
}

- (void)buildWorkshopTabIn:(UIView *)host {
    UIView *container = [[UIView alloc] init];
    self.tabWorkshopView = container;
    [self pinChild:container toHost:host];

    self.searchField = [self makeTextFieldWithPlaceholder:@"Search tModLoader Workshop mods..." secure:NO];
    UIButton *searchBtn = [self makeButtonWithTitle:@"Search"
                                              color:[UIColor colorWithRed:0.18 green:0.48 blue:0.72 alpha:1.0]
                                             action:@selector(handleWorkshopSearch)];
    UIButton *popularBtn = [self makeButtonWithTitle:@"Popular"
                                               color:[UIColor colorWithRed:0.32 green:0.36 blue:0.55 alpha:1.0]
                                              action:@selector(handleWorkshopPopular)];
    [searchBtn setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];
    [popularBtn setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];

    UIStackView *searchRow = [[UIStackView alloc] initWithArrangedSubviews:@[self.searchField, searchBtn, popularBtn]];
    searchRow.translatesAutoresizingMaskIntoConstraints = NO;
    searchRow.axis = UILayoutConstraintAxisHorizontal;
    searchRow.spacing = 8.0;

    self.directIdField = [self makeTextFieldWithPlaceholder:@"Workshop ID or Steam URL (mod or collection)" secure:NO];
    UIButton *installIdBtn = [self makeButtonWithTitle:@"Install ID"
                                                 color:[UIColor colorWithRed:0.18 green:0.52 blue:0.36 alpha:1.0]
                                                action:@selector(handleInstallDirectId)];
    [installIdBtn setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];

    UIStackView *idRow = [[UIStackView alloc] initWithArrangedSubviews:@[self.directIdField, installIdBtn]];
    idRow.translatesAutoresizingMaskIntoConstraints = NO;
    idRow.axis = UILayoutConstraintAxisHorizontal;
    idRow.spacing = 8.0;

    self.workshopTable = [[UITableView alloc] initWithFrame:CGRectZero style:UITableViewStylePlain];
    self.workshopTable.translatesAutoresizingMaskIntoConstraints = NO;
    self.workshopTable.backgroundColor = [UIColor colorWithRed:0.08 green:0.10 blue:0.15 alpha:1.0];
    self.workshopTable.separatorColor = [UIColor colorWithWhite:1.0 alpha:0.10];
    self.workshopTable.layer.cornerRadius = 10.0;
    self.workshopTable.estimatedRowHeight = 72.0;
    self.workshopTable.rowHeight = UITableViewAutomaticDimension;
    self.workshopTable.dataSource = self;
    self.workshopTable.delegate = self;

    [container addSubview:searchRow];
    [container addSubview:idRow];
    [container addSubview:self.workshopTable];

    [NSLayoutConstraint activateConstraints:@[
        [searchRow.topAnchor constraintEqualToAnchor:container.topAnchor],
        [searchRow.leadingAnchor constraintEqualToAnchor:container.leadingAnchor],
        [searchRow.trailingAnchor constraintEqualToAnchor:container.trailingAnchor],

        [idRow.topAnchor constraintEqualToAnchor:searchRow.bottomAnchor constant:8.0],
        [idRow.leadingAnchor constraintEqualToAnchor:container.leadingAnchor],
        [idRow.trailingAnchor constraintEqualToAnchor:container.trailingAnchor],

        [self.workshopTable.topAnchor constraintEqualToAnchor:idRow.bottomAnchor constant:8.0],
        [self.workshopTable.leadingAnchor constraintEqualToAnchor:container.leadingAnchor],
        [self.workshopTable.trailingAnchor constraintEqualToAnchor:container.trailingAnchor],
        [self.workshopTable.bottomAnchor constraintEqualToAnchor:container.bottomAnchor]
    ]];
}

- (void)buildInstalledTabIn:(UIView *)host {
    UIView *container = [[UIView alloc] init];
    self.tabInstalledView = container;
    [self pinChild:container toHost:host];

    self.installedHeaderLabel = [self makeLabelWithText:@"Installed Mods (Documents/tModLoader/Mods/): 0"
                                                   font:[UIFont systemFontOfSize:13.5 weight:UIFontWeightSemibold]
                                                  color:[UIColor colorWithWhite:0.90 alpha:1.0]];
    UIButton *refreshBtn = [self makeButtonWithTitle:@"Refresh"
                                               color:[UIColor colorWithRed:0.20 green:0.38 blue:0.65 alpha:1.0]
                                              action:@selector(handleRefreshStatus)];
    [refreshBtn setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];

    UIStackView *topRow = [[UIStackView alloc] initWithArrangedSubviews:@[self.installedHeaderLabel, refreshBtn]];
    topRow.translatesAutoresizingMaskIntoConstraints = NO;
    topRow.axis = UILayoutConstraintAxisHorizontal;
    topRow.alignment = UIStackViewAlignmentCenter;
    topRow.spacing = 8.0;

    self.installedTable = [[UITableView alloc] initWithFrame:CGRectZero style:UITableViewStylePlain];
    self.installedTable.translatesAutoresizingMaskIntoConstraints = NO;
    self.installedTable.backgroundColor = [UIColor colorWithRed:0.08 green:0.10 blue:0.15 alpha:1.0];
    self.installedTable.separatorColor = [UIColor colorWithWhite:1.0 alpha:0.10];
    self.installedTable.layer.cornerRadius = 10.0;
    self.installedTable.estimatedRowHeight = 64.0;
    self.installedTable.rowHeight = UITableViewAutomaticDimension;
    self.installedTable.dataSource = self;
    self.installedTable.delegate = self;

    [container addSubview:topRow];
    [container addSubview:self.installedTable];

    [NSLayoutConstraint activateConstraints:@[
        [topRow.topAnchor constraintEqualToAnchor:container.topAnchor],
        [topRow.leadingAnchor constraintEqualToAnchor:container.leadingAnchor],
        [topRow.trailingAnchor constraintEqualToAnchor:container.trailingAnchor],

        [self.installedTable.topAnchor constraintEqualToAnchor:topRow.bottomAnchor constant:8.0],
        [self.installedTable.leadingAnchor constraintEqualToAnchor:container.leadingAnchor],
        [self.installedTable.trailingAnchor constraintEqualToAnchor:container.trailingAnchor],
        [self.installedTable.bottomAnchor constraintEqualToAnchor:container.bottomAnchor]
    ]];
}

- (void)buildPs5SyncTabIn:(UIView *)host {
    UIScrollView *scroll = [[UIScrollView alloc] init];
    self.tabPs5SyncView = scroll;
    [self pinChild:scroll toHost:host];

    UIStackView *stack = [[UIStackView alloc] init];
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    stack.axis = UILayoutConstraintAxisVertical;
    stack.spacing = 12.0;
    [scroll addSubview:stack];

    [NSLayoutConstraint activateConstraints:@[
        [stack.topAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.topAnchor constant:4.0],
        [stack.leadingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.leadingAnchor],
        [stack.trailingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.trailingAnchor],
        [stack.bottomAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.bottomAnchor constant:-12.0],
        [stack.widthAnchor constraintEqualToAnchor:scroll.frameLayoutGuide.widthAnchor]
    ]];

    UIView *connCard = [self makeCardView];
    UILabel *connTitle = [self makeLabelWithText:@"PS5 FTP Sync (ftpsrv :2121 -> /data/tmodloader)"
                                            font:[UIFont systemFontOfSize:15.0 weight:UIFontWeightSemibold]
                                           color:[UIColor whiteColor]];
    UILabel *connHint = [self makeLabelWithText:@"Enter your PS5 LAN IP (with ftpsrv running on port 2121) to transfer characters (including F10 overrides), worlds, mods, or full Terraria Content directly over Wi-Fi."
                                           font:[UIFont systemFontOfSize:12.5 weight:UIFontWeightRegular]
                                          color:[UIColor colorWithWhite:0.78 alpha:1.0]];

    self.ps5HostField = [self makeTextFieldWithPlaceholder:@"PS5 IP (e.g. 192.168.1.x)" secure:NO];
    self.ps5HostField.keyboardType = UIKeyboardTypeNumbersAndPunctuation;
    NSString *savedHost = [[NSUserDefaults standardUserDefaults] stringForKey:@"TMLPs5SyncHost"];
    if (savedHost.length > 0) self.ps5HostField.text = savedHost;

    self.ps5PortField = [self makeTextFieldWithPlaceholder:@"Port (2121)" secure:NO];
    self.ps5PortField.keyboardType = UIKeyboardTypeNumberPad;
    NSString *savedPort = [[NSUserDefaults standardUserDefaults] stringForKey:@"TMLPs5SyncPort"];
    self.ps5PortField.text = savedPort.length > 0 ? savedPort : @"2121";

    UIStackView *addrRow = [[UIStackView alloc] initWithArrangedSubviews:@[self.ps5HostField, self.ps5PortField]];
    addrRow.axis = UILayoutConstraintAxisHorizontal;
    addrRow.spacing = 8.0;
    [self.ps5PortField.widthAnchor constraintEqualToConstant:110.0].active = YES;

    UIStackView *connStack = [[UIStackView alloc] initWithArrangedSubviews:@[connTitle, connHint, addrRow]];
    connStack.translatesAutoresizingMaskIntoConstraints = NO;
    connStack.axis = UILayoutConstraintAxisVertical;
    connStack.spacing = 8.0;
    [connCard addSubview:connStack];
    [NSLayoutConstraint activateConstraints:@[
        [connStack.topAnchor constraintEqualToAnchor:connCard.topAnchor constant:12.0],
        [connStack.leadingAnchor constraintEqualToAnchor:connCard.leadingAnchor constant:14.0],
        [connStack.trailingAnchor constraintEqualToAnchor:connCard.trailingAnchor constant:-14.0],
        [connStack.bottomAnchor constraintEqualToAnchor:connCard.bottomAnchor constant:-12.0]
    ]];

    UILabel *savesSub = nil;
    UIButton *exportSavesBtn = [self makeButtonWithTitle:@"Export Saves"
                                                   color:[UIColor colorWithRed:0.16 green:0.54 blue:0.38 alpha:1.0]
                                                  action:@selector(handlePs5ExportSaves)];
    UIView *savesCard = [self makeSetupRowWithTitle:@"1. Characters, Worlds & F10 Overrides"
                                        statusLabel:&savesSub
                                             button:exportSavesBtn];
    savesSub.text = @"Pushes Players/ (.plr, .tplr, .iosoverrides.json), Worlds/ and config.json";

    UILabel *modsSub = nil;
    UIButton *exportModsBtn = [self makeButtonWithTitle:@"Export Mods"
                                                  color:[UIColor colorWithRed:0.22 green:0.46 blue:0.74 alpha:1.0]
                                                 action:@selector(handlePs5ExportMods)];
    UIView *modsCard = [self makeSetupRowWithTitle:@"2. Installed Mods & ModConfigs"
                                       statusLabel:&modsSub
                                            button:exportModsBtn];
    modsSub.text = @"Pushes .tmod files, enabled.json and ModConfigs (skips unchanged files)";

    UILabel *fullSub = nil;
    UIButton *exportFullBtn = [self makeButtonWithTitle:@"Export All"
                                                  color:[UIColor colorWithRed:0.56 green:0.32 blue:0.72 alpha:1.0]
                                                 action:@selector(handlePs5ExportFull)];
    UIView *fullCard = [self makeSetupRowWithTitle:@"3. Full Transfer (Terraria Content + Mods + Saves)"
                                       statusLabel:&fullSub
                                            button:exportFullBtn];
    fullSub.text = @"Copies Terraria/Content/ + all mods, saves & Steam session to PS5";

    UILabel *pullSub = nil;
    UIButton *pullSavesBtn = [self makeButtonWithTitle:@"Pull Saves"
                                                 color:[UIColor colorWithRed:0.32 green:0.42 blue:0.56 alpha:1.0]
                                                action:@selector(handlePs5PullSaves)];
    UIView *pullCard = [self makeSetupRowWithTitle:@"4. Pull Characters & Worlds from PS5 -> iPad"
                                       statusLabel:&pullSub
                                            button:pullSavesBtn];
    pullSub.text = @"Downloads latest Players/ and Worlds/ back from PS5 to iPad";

    [stack addArrangedSubview:connCard];
    [stack addArrangedSubview:savesCard];
    [stack addArrangedSubview:modsCard];
    [stack addArrangedSubview:fullCard];
    [stack addArrangedSubview:pullCard];
}

#pragma mark - Actions & Events

- (void)updateVisibleTab {
    NSInteger idx = self.tabsControl.selectedSegmentIndex;
    self.tabSetupView.hidden = (idx != 0);
    self.tabSteamView.hidden = (idx != 1);
    self.tabWorkshopView.hidden = (idx != 2);
    self.tabInstalledView.hidden = (idx != 3);
    self.tabPs5SyncView.hidden = (idx != 4);
}

- (void)handleTabChanged:(id)sender {
    (void)sender;
    [self dismissKeyboard];
    [self updateVisibleTab];
}

- (void)handleGoToSteamTab {
    self.tabsControl.selectedSegmentIndex = 1;
    [self updateVisibleTab];
}

- (void)handleGoToWorkshopTab {
    self.tabsControl.selectedSegmentIndex = 2;
    [self updateVisibleTab];
}

- (void)dismissKeyboard {
    [self.view endEditing:YES];
}

- (BOOL)textFieldShouldReturn:(UITextField *)textField {
    if (textField == self.usernameField) {
        [self.passwordField becomeFirstResponder];
    } else if (textField == self.passwordField) {
        [textField resignFirstResponder];
        [self handleSignInCredentials];
    } else if (textField == self.searchField) {
        [textField resignFirstResponder];
        [self handleWorkshopSearch];
    } else if (textField == self.directIdField) {
        [textField resignFirstResponder];
        [self handleInstallDirectId];
    } else {
        [textField resignFirstResponder];
    }
    return YES;
}

- (void)handleDismiss {
    coreclr_host_set_steam_callbacks(NULL, NULL);
    [self dismissViewControllerAnimated:YES completion:nil];
}

- (void)triggerBootAndInit {
    uint32_t csFlags = 0;
    BOOL hasDebug = jit_get_cs_status(&csFlags) && ((csFlags & 0x10000000u) != 0);
    if (!coreclr_host_is_ready() && !hasDebug) {
        self.coreClrStatusLabel.text = @"Blocked: Attach StikDebug first (CS_DEBUGGED=NO)";
        self.coreClrStatusLabel.textColor = [UIColor colorWithRed:1.0 green:0.55 blue:0.45 alpha:1.0];
        [self appendLog:@"[CLR] Attach StikDebug universal.js first, then tap Boot CoreCLR."];
        return;
    }

    self.coreClrStatusLabel.text = @"Booting CoreCLR + SteamBridge...";
    self.coreClrStatusLabel.textColor = [UIColor colorWithRed:1.0 green:0.86 blue:0.40 alpha:1.0];
    self.bootCoreClrButton.enabled = NO;
    coreclr_host_boot_and_init_steam_async(&on_steam_boot_done);
}

- (void)handleBootFinished:(BOOL)ok {
    self.bootCoreClrButton.enabled = YES;
    if (!ok) {
        self.coreClrStatusLabel.text = @"CoreCLR failed (check HUD log / Attach StikDebug)";
        self.coreClrStatusLabel.textColor = [UIColor colorWithRed:1.0 green:0.45 blue:0.45 alpha:1.0];
        [self appendLog:@"[CLR] Failed to initialize CoreCLR / SteamBridge."];
        return;
    }

    self.coreClrStatusLabel.text = @"Ready (.NET CoreCLR + TXM JIT)";
    self.coreClrStatusLabel.textColor = [UIColor colorWithRed:0.45 green:0.95 blue:0.60 alpha:1.0];
    [self appendLog:@"[CLR] SteamBridge ready. Checking status & saved session..."];
    send_steam_json_command(@"get_status", @{});
    send_steam_json_command(@"try_auto_login", @{});
}

- (void)handleRefreshStatus {
    send_steam_json_command(@"get_status", @{});
}

- (NSDictionary *)ps5SyncTargetArgs:(NSString *)mode {
    [self dismissKeyboard];
    NSString *host = [self.ps5HostField.text stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"";
    NSString *portStr = [self.ps5PortField.text stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"2121";
    int port = portStr.intValue > 0 ? portStr.intValue : 2121;
    if (host.length > 0) {
        [[NSUserDefaults standardUserDefaults] setObject:host forKey:@"TMLPs5SyncHost"];
        [[NSUserDefaults standardUserDefaults] setObject:[NSString stringWithFormat:@"%d", port] forKey:@"TMLPs5SyncPort"];
    }
    return @{ @"host": host, @"port": @(port), @"mode": mode ?: @"saves" };
}

- (void)handlePs5ExportSaves {
    NSDictionary *args = [self ps5SyncTargetArgs:@"saves"];
    [self appendLog:[NSString stringWithFormat:@"[PS5Sync] Exporting Characters, Worlds & Overrides to %@:%@...", args[@"host"], args[@"port"]]];
    send_steam_json_command(@"ps5_export", args);
}

- (void)handlePs5ExportMods {
    NSDictionary *args = [self ps5SyncTargetArgs:@"mods"];
    [self appendLog:[NSString stringWithFormat:@"[PS5Sync] Exporting Mods & ModConfigs to %@:%@...", args[@"host"], args[@"port"]]];
    send_steam_json_command(@"ps5_export", args);
}

- (void)handlePs5ExportFull {
    NSDictionary *args = [self ps5SyncTargetArgs:@"full"];
    [self appendLog:[NSString stringWithFormat:@"[PS5Sync] Exporting full Terraria Content + Mods + Saves to %@:%@...", args[@"host"], args[@"port"]]];
    send_steam_json_command(@"ps5_export", args);
}

- (void)handlePs5PullSaves {
    NSDictionary *args = [self ps5SyncTargetArgs:@"pull_saves"];
    [self appendLog:[NSString stringWithFormat:@"[PS5Sync] Pulling Characters & Worlds from %@:%@...", args[@"host"], args[@"port"]]];
    send_steam_json_command(@"ps5_pull_saves", args);
}

- (void)handleDownloadTml {
    [self appendLog:@"[TML] Requesting tModLoader 1.4.5 download..."];
    send_steam_json_command(@"download_tml", @{});
}

- (void)updateLaunchButtonState {
    BOOL ready = self.tmlReady && self.terrariaReady;
    self.launchTmlButton.enabled = ready;
    self.launchTmlButton.alpha = ready ? 1.0 : 0.45;
}

- (void)handleLaunchTmlButton {
    steam_ui_launch_cb cb = g_launch_cb;
    coreclr_host_set_steam_callbacks(NULL, NULL);
    [self dismissViewControllerAnimated:YES completion:^{
        if (cb) {
            cb();
        }
    }];
}

- (void)handleDownloadTerraria {
    if (!self.loggedOn) {
        [self appendLog:@"[TERRARIA] Please sign in to Steam first."];
        self.tabsControl.selectedSegmentIndex = 1;
        [self updateVisibleTab];
        return;
    }
    [self appendLog:@"[TERRARIA] Starting PC Terraria Content/ download (AppID 105600)..."];
    send_steam_json_command(@"download_terraria", @{});
}

- (void)handleGenerateQr {
    [self appendLog:@"[STEAM] Requesting QR login challenge..."];
    send_steam_json_command(@"login_qr", @{});
}

- (void)handleCopyQr {
    if (self.currentQrUrl.length > 0) {
        UIPasteboard.generalPasteboard.string = self.currentQrUrl;
        [self appendLog:@"[STEAM] Copied QR login URL to clipboard."];
    }
}

- (void)handleSignInCredentials {
    [self dismissKeyboard];
    NSString *user = [self.usernameField.text stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"";
    NSString *pass = self.passwordField.text ?: @"";
    if (user.length == 0 || pass.length == 0) {
        [self appendLog:@"[STEAM] Enter both Steam username and password."];
        return;
    }
    [self appendLog:[NSString stringWithFormat:@"[STEAM] Signing in as '%@'...", user]];
    send_steam_json_command(@"login_credentials", @{
        @"username": user,
        @"password": pass,
        @"remember": @(self.rememberSwitch.on)
    });
}

- (void)handleSignOut {
    send_steam_json_command(@"logout", @{});
}

- (void)handleWorkshopSearch {
    [self dismissKeyboard];
    NSString *query = self.searchField.text ?: @"";
    send_steam_json_command(@"workshop_search", @{ @"query": query, @"page": @(1) });
}

- (void)handleWorkshopPopular {
    [self dismissKeyboard];
    self.searchField.text = @"";
    send_steam_json_command(@"workshop_search", @{ @"query": @"", @"page": @(1) });
}

- (void)handleInstallDirectId {
    [self dismissKeyboard];
    NSString *input = [self.directIdField.text stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"";
    if (input.length == 0) {
        [self appendLog:@"[WORKSHOP] Enter a Workshop ID or URL first."];
        return;
    }
    [self appendLog:[NSString stringWithFormat:@"[WORKSHOP] Installing '%@'...", input]];
    send_steam_json_command(@"workshop_install", @{ @"input": input });
}

- (void)handleCancel {
    send_steam_json_command(@"cancel", @{});
}

#pragma mark - Managed Event Handling

- (void)handleManagedEvent:(NSString *)eventType payload:(NSDictionary *)payload {
    if ([eventType isEqualToString:@"status"]) {
        NSDictionary *auth = [payload[@"auth"] isKindOfClass:[NSDictionary class]] ? payload[@"auth"] : nil;
        NSDictionary *terraria = [payload[@"terraria"] isKindOfClass:[NSDictionary class]] ? payload[@"terraria"] : nil;
        NSDictionary *tml = [payload[@"tml"] isKindOfClass:[NSDictionary class]] ? payload[@"tml"] : nil;
        NSNumber *modCount = payload[@"modCount"];
        id busyObj = payload[@"busyOp"];
        BOOL busy = (busyObj != nil && busyObj != [NSNull null]);
        [self updateBusy:busy];

        if (auth) {
            [self applyAuthDict:auth];
        }
        if (tml) {
            BOOL installed = [tml[@"installed"] boolValue];
            self.tmlReady = installed;
            NSString *tag = [tml[@"tag"] isKindOfClass:[NSString class]] ? tml[@"tag"] : @"";
            if (installed) {
                self.tmlStatusLabel.text = [NSString stringWithFormat:@"Installed (%@)", tag.length > 0 ? tag : @"ready"];
                self.tmlStatusLabel.textColor = [UIColor colorWithRed:0.45 green:0.95 blue:0.60 alpha:1.0];
            } else {
                self.tmlStatusLabel.text = @"Not installed in Documents/tModLoader/";
                self.tmlStatusLabel.textColor = [UIColor colorWithWhite:0.86 alpha:1.0];
            }
        }
        if (terraria) {
            BOOL installed = [terraria[@"installed"] boolValue];
            self.terrariaReady = installed;
            if (installed) {
                NSInteger files = [terraria[@"fileCount"] integerValue];
                double mib = [terraria[@"totalBytes"] doubleValue] / (1024.0 * 1024.0);
                self.terrariaStatusLabel.text = [NSString stringWithFormat:@"Ready (%ld files, %.1f MiB)", (long)files, mib];
                self.terrariaStatusLabel.textColor = [UIColor colorWithRed:0.45 green:0.95 blue:0.60 alpha:1.0];
            } else {
                self.terrariaStatusLabel.text = @"Not downloaded (requires PC Terraria on Steam)";
                self.terrariaStatusLabel.textColor = [UIColor colorWithWhite:0.86 alpha:1.0];
            }
        }
        [self updateLaunchButtonState];
        if ([modCount isKindOfClass:[NSNumber class]]) {
            self.setupModsStatusLabel.text = [NSString stringWithFormat:@"%ld .tmod file(s) installed", (long)modCount.integerValue];
        }
    } else if ([eventType isEqualToString:@"auth"]) {
        [self applyAuthDict:payload];
    } else if ([eventType isEqualToString:@"progress"]) {
        double frac = [payload[@"fraction"] doubleValue];
        NSString *msg = [payload[@"message"] isKindOfClass:[NSString class]] ? payload[@"message"] : @"Working...";
        BOOL busy = [payload[@"busy"] boolValue];
        [self updateBusy:busy];
        self.progressView.progress = (float)MAX(0.0, MIN(1.0, frac));
        self.progressLabel.text = msg;
        if ([msg hasPrefix:@"Error:"] || [msg hasSuffix:@"!"] || [msg isEqualToString:@"Cancelled"]) {
            [self appendLog:[NSString stringWithFormat:@"[STATUS] %@", msg]];
        }
    } else if ([eventType isEqualToString:@"qr"]) {
        NSString *url = [payload[@"url"] isKindOfClass:[NSString class]] ? payload[@"url"] : @"";
        self.currentQrUrl = url;
        if (url.length > 0) {
            self.qrImageView.image = [self renderQrImageForString:url];
            self.qrHintLabel.text = @"Scan this QR code with the Steam Mobile App -> Confirm Sign-In.";
            self.qrCopyButton.enabled = YES;
            self.qrCopyButton.alpha = 1.0;
            [self appendLog:@"[STEAM] QR code generated. Scan with Steam Mobile App."];
        } else {
            self.qrImageView.image = nil;
            self.qrHintLabel.text = @"Tap 'Generate QR Code' and scan with Steam Mobile App.";
            self.qrCopyButton.enabled = NO;
            self.qrCopyButton.alpha = 0.5;
        }
    } else if ([eventType isEqualToString:@"search_results"]) {
        NSArray *items = [payload[@"items"] isKindOfClass:[NSArray class]] ? payload[@"items"] : @[];
        self.searchResults = items;
        [self.workshopTable reloadData];
        [self appendLog:[NSString stringWithFormat:@"[WORKSHOP] Loaded %lu search results.", (unsigned long)items.count]];
    } else if ([eventType isEqualToString:@"installed_mods"]) {
        NSArray *items = [payload[@"items"] isKindOfClass:[NSArray class]] ? payload[@"items"] : @[];
        self.installedMods = items;
        self.installedHeaderLabel.text = [NSString stringWithFormat:@"Installed Mods (Documents/tModLoader/Mods/): %lu", (unsigned long)items.count];
        self.setupModsStatusLabel.text = [NSString stringWithFormat:@"%lu .tmod file(s) installed", (unsigned long)items.count];
        [self.installedTable reloadData];
    }
}

- (void)applyAuthDict:(NSDictionary *)auth {
    self.loggedOn = [auth[@"loggedOn"] boolValue];
    NSString *stateText = [auth[@"stateText"] isKindOfClass:[NSString class]] ? auth[@"stateText"] : @"Signed out";
    NSString *steamId = [auth[@"steamId"] isKindOfClass:[NSString class]] ? auth[@"steamId"] : @"";
    NSString *acct = [auth[@"accountName"] isKindOfClass:[NSString class]] ? auth[@"accountName"] : @"";

    if (self.loggedOn && acct.length > 0) {
        NSString *full = steamId.length > 0
            ? [NSString stringWithFormat:@"Signed in as %@ (%@)", acct, steamId]
            : [NSString stringWithFormat:@"Signed in as %@", acct];
        self.steamAuthLabel.text = full;
        self.steamAuthLabel.textColor = [UIColor colorWithRed:0.45 green:0.95 blue:0.60 alpha:1.0];
        self.setupSteamStatusLabel.text = full;
        self.setupSteamStatusLabel.textColor = [UIColor colorWithRed:0.45 green:0.95 blue:0.60 alpha:1.0];
    } else {
        self.steamAuthLabel.text = stateText;
        self.steamAuthLabel.textColor = [UIColor colorWithRed:0.45 green:0.88 blue:1.0 alpha:1.0];
        self.setupSteamStatusLabel.text = stateText;
        self.setupSteamStatusLabel.textColor = [UIColor colorWithWhite:0.86 alpha:1.0];
    }
}

- (void)updateBusy:(BOOL)busy {
    self.isBusy = busy;
    self.cancelButton.enabled = busy;
    self.cancelButton.alpha = busy ? 1.0 : 0.45;
}

- (void)presentPromptWithTitle:(NSString *)title message:(NSString *)message requestId:(int)requestId {
    UIAlertController *alert = [UIAlertController alertControllerWithTitle:title
                                                                   message:message
                                                            preferredStyle:UIAlertControllerStyleAlert];
    [alert addTextFieldWithConfigurationHandler:^(UITextField *tf) {
        tf.placeholder = @"Code";
        tf.autocapitalizationType = UITextAutocapitalizationTypeAllCharacters;
        tf.autocorrectionType = UITextAutocorrectionTypeNo;
    }];

    [alert addAction:[UIAlertAction actionWithTitle:@"Cancel"
                                              style:UIAlertActionStyleCancel
                                            handler:^(UIAlertAction *action) {
        (void)action;
        send_steam_json_command(@"prompt_response", @{ @"requestId": @(requestId), @"value": [NSNull null] });
    }]];

    [alert addAction:[UIAlertAction actionWithTitle:@"Submit"
                                              style:UIAlertActionStyleDefault
                                            handler:^(UIAlertAction *action) {
        (void)action;
        NSString *val = alert.textFields.firstObject.text ?: @"";
        send_steam_json_command(@"prompt_response", @{ @"requestId": @(requestId), @"value": val });
    }]];

    [self presentViewController:alert animated:YES completion:nil];
}

- (UIImage *)renderQrImageForString:(NSString *)text {
    NSData *data = [text dataUsingEncoding:NSUTF8StringEncoding];
    CIFilter *filter = [CIFilter filterWithName:@"CIQRCodeGenerator"];
    [filter setValue:data forKey:@"inputMessage"];
    [filter setValue:@"M" forKey:@"inputCorrectionLevel"];
    CIImage *output = filter.outputImage;
    if (!output) {
        return nil;
    }

    CGAffineTransform scale = CGAffineTransformMakeScale(8.0, 8.0);
    CIImage *scaled = [[output imageBySamplingNearest] imageByApplyingTransform:scale];
    if (!g_ciContext) {
        g_ciContext = [CIContext contextWithOptions:nil];
    }
    CGImageRef cgImg = [g_ciContext createCGImage:scaled fromRect:scaled.extent];
    if (!cgImg) {
        return nil;
    }
    UIImage *uiImg = [UIImage imageWithCGImage:cgImg];
    CGImageRelease(cgImg);
    self.qrImageView.layer.magnificationFilter = kCAFilterNearest;
    return uiImg;
}

- (void)appendLog:(NSString *)line {
    [self.logBuffer appendString:line];
    [self.logBuffer appendString:@"\n"];
    if (self.logBuffer.length > 12288) {
        [self.logBuffer deleteCharactersInRange:NSMakeRange(0, self.logBuffer.length - 8192)];
    }
    self.logView.text = self.logBuffer;
    if (self.logView.text.length > 0) {
        [self.logView scrollRangeToVisible:NSMakeRange(self.logView.text.length - 1, 1)];
    }
}

#pragma mark - UITableViewDataSource / UITableViewDelegate

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    (void)section;
    if (tableView == self.workshopTable) {
        return (NSInteger)self.searchResults.count;
    }
    return (NSInteger)self.installedMods.count;
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    if (tableView == self.workshopTable) {
        static NSString *reuseId = @"WorkshopCell";
        UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:reuseId];
        if (!cell) {
            cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleSubtitle reuseIdentifier:reuseId];
            cell.backgroundColor = [UIColor clearColor];
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
            cell.textLabel.textColor = [UIColor whiteColor];
            cell.textLabel.font = [UIFont systemFontOfSize:14.0 weight:UIFontWeightSemibold];
            cell.detailTextLabel.textColor = [UIColor colorWithWhite:0.75 alpha:1.0];
            cell.detailTextLabel.font = [UIFont monospacedSystemFontOfSize:11.5 weight:UIFontWeightRegular];
            cell.detailTextLabel.numberOfLines = 2;

            UIButton *btn = [self makeButtonWithTitle:@"Install"
                                                color:[UIColor colorWithRed:0.18 green:0.52 blue:0.36 alpha:1.0]
                                               action:@selector(handleInstallRowButton:)];
            btn.translatesAutoresizingMaskIntoConstraints = YES;
            [btn sizeToFit];
            cell.accessoryView = btn;
        }

        NSDictionary *item = self.searchResults[(NSUInteger)indexPath.row];
        NSString *title = [item[@"title"] isKindOfClass:[NSString class]] ? item[@"title"] : @"";
        NSString *itemId = [item[@"id"] isKindOfClass:[NSString class]] ? item[@"id"] : @"";
        NSInteger subs = [item[@"subscriptions"] integerValue];
        double mb = [item[@"fileSize"] doubleValue] / (1024.0 * 1024.0);
        NSString *desc = [item[@"shortDescription"] isKindOfClass:[NSString class]] ? item[@"shortDescription"] : @"";

        cell.textLabel.text = title;
        cell.detailTextLabel.text = desc.length > 0
            ? [NSString stringWithFormat:@"ID:%@ | %ld subs | %.1f MiB\n%@", itemId, (long)subs, mb, desc]
            : [NSString stringWithFormat:@"ID:%@ | %ld subs | %.1f MiB", itemId, (long)subs, mb];
        cell.accessoryView.tag = indexPath.row;
        return cell;
    } else {
        static NSString *reuseId = @"InstalledModCell";
        UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:reuseId];
        if (!cell) {
            cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleSubtitle reuseIdentifier:reuseId];
            cell.backgroundColor = [UIColor clearColor];
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
            cell.textLabel.textColor = [UIColor whiteColor];
            cell.textLabel.font = [UIFont monospacedSystemFontOfSize:13.5 weight:UIFontWeightSemibold];
            cell.detailTextLabel.textColor = [UIColor colorWithWhite:0.75 alpha:1.0];
            cell.detailTextLabel.font = [UIFont monospacedSystemFontOfSize:11.5 weight:UIFontWeightRegular];

            UIButton *btn = [self makeButtonWithTitle:@"Delete"
                                                color:[UIColor colorWithRed:0.62 green:0.22 blue:0.22 alpha:1.0]
                                               action:@selector(handleDeleteRowButton:)];
            btn.translatesAutoresizingMaskIntoConstraints = YES;
            [btn sizeToFit];
            cell.accessoryView = btn;
        }

        NSDictionary *item = self.installedMods[(NSUInteger)indexPath.row];
        NSString *fileName = [item[@"fileName"] isKindOfClass:[NSString class]] ? item[@"fileName"] : @"";
        double mb = [item[@"sizeBytes"] doubleValue] / (1024.0 * 1024.0);
        NSString *title = [item[@"title"] isKindOfClass:[NSString class]] ? item[@"title"] : @"Local .tmod";
        NSString *wid = [item[@"workshopId"] isKindOfClass:[NSString class]] ? item[@"workshopId"] : @"n/a";
        NSString *ver = [item[@"modVersionFolder"] isKindOfClass:[NSString class]] ? item[@"modVersionFolder"] : @"root";

        cell.textLabel.text = fileName;
        cell.detailTextLabel.text = [NSString stringWithFormat:@"%.2f MiB | %@ | ID:%@ (%@)", mb, title, wid, ver];
        cell.accessoryView.tag = indexPath.row;
        return cell;
    }
}

- (void)handleInstallRowButton:(UIButton *)sender {
    NSInteger row = sender.tag;
    if (row < 0 || row >= (NSInteger)self.searchResults.count) {
        return;
    }
    NSDictionary *item = self.searchResults[(NSUInteger)row];
    NSString *itemId = [item[@"id"] isKindOfClass:[NSString class]] ? item[@"id"] : @"";
    NSString *title = [item[@"title"] isKindOfClass:[NSString class]] ? item[@"title"] : itemId;
    if (itemId.length == 0) {
        return;
    }
    [self appendLog:[NSString stringWithFormat:@"[WORKSHOP] Installing '%@' (%@)...", title, itemId]];
    send_steam_json_command(@"workshop_install", @{ @"input": itemId });
}

- (void)handleDeleteRowButton:(UIButton *)sender {
    NSInteger row = sender.tag;
    if (row < 0 || row >= (NSInteger)self.installedMods.count) {
        return;
    }
    NSDictionary *item = self.installedMods[(NSUInteger)row];
    NSString *fileName = [item[@"fileName"] isKindOfClass:[NSString class]] ? item[@"fileName"] : @"";
    if (fileName.length == 0) {
        return;
    }

    UIAlertController *confirm = [UIAlertController alertControllerWithTitle:@"Delete Mod?"
                                                                     message:[NSString stringWithFormat:@"Remove %@ from Documents/tModLoader/Mods/?", fileName]
                                                              preferredStyle:UIAlertControllerStyleAlert];
    [confirm addAction:[UIAlertAction actionWithTitle:@"Cancel" style:UIAlertActionStyleCancel handler:nil]];
    [confirm addAction:[UIAlertAction actionWithTitle:@"Delete"
                                                style:UIAlertActionStyleDestructive
                                              handler:^(UIAlertAction *action) {
        (void)action;
        send_steam_json_command(@"delete_mod", @{ @"fileName": fileName });
    }]];
    [self presentViewController:confirm animated:YES completion:nil];
}

@end

static UIViewController *find_top_view_controller(UIWindow *window) {
    UIViewController *vc = window.rootViewController;
    while (vc.presentedViewController) {
        vc = vc.presentedViewController;
    }
    return vc;
}

void steam_ui_present(void *ui_window_ptr) {
    if (!ui_window_ptr) {
        hud_log("[UI] Cannot present Steam & Mods UI: missing UIWindow.");
        return;
    }

    UIWindow *window = (__bridge UIWindow *)ui_window_ptr;
    dispatch_block_t presentBlock = ^{
        UIViewController *top = find_top_view_controller(window);
        if (!top) {
            hud_log("[UI] Cannot present Steam & Mods UI: no rootViewController.");
            return;
        }
        if ([top isKindOfClass:[UINavigationController class]]) {
            UINavigationController *existingNav = (UINavigationController *)top;
            if ([existingNav.topViewController isKindOfClass:[TMLSteamManagerViewController class]]) {
                return;
            }
        }

        TMLSteamManagerViewController *steamVC = [[TMLSteamManagerViewController alloc] init];
        UINavigationController *nav = [[UINavigationController alloc] initWithRootViewController:steamVC];
        nav.modalPresentationStyle = UIModalPresentationPageSheet;
        nav.preferredContentSize = CGSizeMake(760.0, 740.0);
        [top presentViewController:nav animated:YES completion:nil];
    };

    if ([NSThread isMainThread]) {
        presentBlock();
    } else {
        dispatch_async(dispatch_get_main_queue(), presentBlock);
    }
}

void steam_ui_set_launch_callback(void (*on_launch_tml)(void)) {
    g_launch_cb = on_launch_tml;
}

void steam_ui_dismiss(void) {
    dispatch_block_t dismissBlock = ^{
        TMLSteamManagerViewController *vc = g_activeSteamVC;
        if (vc) {
            coreclr_host_set_steam_callbacks(NULL, NULL);
            [vc dismissViewControllerAnimated:NO completion:nil];
        }
    };
    if ([NSThread isMainThread]) {
        dismissBlock();
    } else {
        dispatch_async(dispatch_get_main_queue(), dismissBlock);
    }
}

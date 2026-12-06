#import "hud_overlay.h"

#import <UIKit/UIKit.h>
#include <stdio.h>
#include <string.h>

@interface TMLHudController : NSObject
@property (nonatomic, weak) UIView *rootView;
@property (nonatomic, strong) UIView *panelView;
@property (nonatomic, strong) UILabel *titleLabel;
@property (nonatomic, strong) UILabel *statusLabel;
@property (nonatomic, strong) UITextView *logView;
@property (nonatomic, strong) UIButton *showButton;
@property (nonatomic, strong) UIView *cursorDot;
@property (nonatomic, strong) NSMutableString *logBuffer;
@property (nonatomic, assign) hud_action_cb onRefresh;
@property (nonatomic, assign) hud_action_cb onMapJit;
@property (nonatomic, assign) hud_action_cb onJit26;
@end

static TMLHudController *g_hud = nil;

@implementation TMLHudController

- (UIButton *)makeButtonWithTitle:(NSString *)title color:(UIColor *)color action:(SEL)sel {
    UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
    btn.translatesAutoresizingMaskIntoConstraints = NO;
    [btn setTitle:title forState:UIControlStateNormal];
    [btn setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
    btn.titleLabel.font = [UIFont monospacedSystemFontOfSize:13.0 weight:UIFontWeightSemibold];
    btn.backgroundColor = color;
    btn.layer.cornerRadius = 8.0;
    btn.contentEdgeInsets = UIEdgeInsetsMake(8.0, 12.0, 8.0, 12.0);
    [btn addTarget:self action:sel forControlEvents:UIControlEventTouchUpInside];
    return btn;
}

- (void)attachToWindow:(UIWindow *)window {
    UIView *host = window.rootViewController.view ?: window;
    self.rootView = host;
    self.logBuffer = [NSMutableString string];

    self.cursorDot = [[UIView alloc] initWithFrame:CGRectMake(0, 0, 18, 18)];
    self.cursorDot.backgroundColor = [UIColor colorWithRed:0.15 green:0.90 blue:0.95 alpha:0.9];
    self.cursorDot.layer.cornerRadius = 9.0;
    self.cursorDot.layer.borderWidth = 2.0;
    self.cursorDot.layer.borderColor = [UIColor whiteColor].CGColor;
    self.cursorDot.userInteractionEnabled = NO;
    self.cursorDot.center = CGPointMake(host.bounds.size.width * 0.5, host.bounds.size.height * 0.5);
    [host addSubview:self.cursorDot];

    self.panelView = [[UIView alloc] init];
    self.panelView.translatesAutoresizingMaskIntoConstraints = NO;
    self.panelView.backgroundColor = [UIColor colorWithRed:0.05 green:0.07 blue:0.11 alpha:0.84];
    self.panelView.layer.cornerRadius = 14.0;
    self.panelView.layer.borderWidth = 1.0;
    self.panelView.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.16].CGColor;
    [host addSubview:self.panelView];

    self.titleLabel = [[UILabel alloc] init];
    self.titleLabel.translatesAutoresizingMaskIntoConstraints = NO;
    self.titleLabel.text = @"tModLoader iOS Probe (M1: FNA3D Metal + DualSense + JIT)";
    self.titleLabel.textColor = [UIColor colorWithRed:0.45 green:0.88 blue:1.0 alpha:1.0];
    self.titleLabel.font = [UIFont monospacedSystemFontOfSize:15.0 weight:UIFontWeightBold];
    [self.panelView addSubview:self.titleLabel];

    self.statusLabel = [[UILabel alloc] init];
    self.statusLabel.translatesAutoresizingMaskIntoConstraints = NO;
    self.statusLabel.text = @"Initializing...";
    self.statusLabel.textColor = [UIColor colorWithWhite:0.92 alpha:1.0];
    self.statusLabel.font = [UIFont monospacedSystemFontOfSize:12.0 weight:UIFontWeightMedium];
    self.statusLabel.numberOfLines = 2;
    [self.panelView addSubview:self.statusLabel];

    UIButton *btnRefresh = [self makeButtonWithTitle:@"Refresh"
                                               color:[UIColor colorWithRed:0.20 green:0.35 blue:0.55 alpha:1.0]
                                              action:@selector(handleRefresh)];
    UIButton *btnMapJit = [self makeButtonWithTitle:@"Test MAP_JIT"
                                              color:[UIColor colorWithRed:0.18 green:0.52 blue:0.36 alpha:1.0]
                                             action:@selector(handleMapJit)];
    UIButton *btnJit26 = [self makeButtonWithTitle:@"Test JIT26"
                                             color:[UIColor colorWithRed:0.65 green:0.36 blue:0.16 alpha:1.0]
                                            action:@selector(handleJit26)];
    UIButton *btnCopy = [self makeButtonWithTitle:@"Copy Log"
                                            color:[UIColor colorWithRed:0.34 green:0.32 blue:0.52 alpha:1.0]
                                           action:@selector(handleCopy)];
    UIButton *btnHide = [self makeButtonWithTitle:@"Hide HUD"
                                            color:[UIColor colorWithWhite:0.25 alpha:1.0]
                                           action:@selector(handleHide)];

    UIStackView *buttons = [[UIStackView alloc] initWithArrangedSubviews:@[
        btnRefresh, btnMapJit, btnJit26, btnCopy, btnHide
    ]];
    buttons.translatesAutoresizingMaskIntoConstraints = NO;
    buttons.axis = UILayoutConstraintAxisHorizontal;
    buttons.spacing = 8.0;
    buttons.distribution = UIStackViewDistributionFillProportionally;
    [self.panelView addSubview:buttons];

    self.logView = [[UITextView alloc] init];
    self.logView.translatesAutoresizingMaskIntoConstraints = NO;
    self.logView.editable = NO;
    self.logView.selectable = YES;
    self.logView.backgroundColor = [UIColor colorWithRed:0.02 green:0.03 blue:0.05 alpha:0.85];
    self.logView.textColor = [UIColor colorWithRed:0.86 green:0.95 blue:0.88 alpha:1.0];
    self.logView.font = [UIFont monospacedSystemFontOfSize:12.0 weight:UIFontWeightRegular];
    self.logView.layer.cornerRadius = 8.0;
    [self.panelView addSubview:self.logView];

    self.showButton = [self makeButtonWithTitle:@"Show HUD"
                                          color:[UIColor colorWithRed:0.10 green:0.14 blue:0.22 alpha:0.88]
                                         action:@selector(handleShow)];
    self.showButton.hidden = YES;
    [host addSubview:self.showButton];

    UILayoutGuide *safe = host.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [self.panelView.topAnchor constraintEqualToAnchor:safe.topAnchor constant:16.0],
        [self.panelView.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:16.0],
        [self.panelView.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-16.0],
        [self.panelView.bottomAnchor constraintLessThanOrEqualToAnchor:safe.bottomAnchor constant:-16.0],
        [self.panelView.heightAnchor constraintLessThanOrEqualToConstant:440.0],

        [self.titleLabel.topAnchor constraintEqualToAnchor:self.panelView.topAnchor constant:12.0],
        [self.titleLabel.leadingAnchor constraintEqualToAnchor:self.panelView.leadingAnchor constant:14.0],
        [self.titleLabel.trailingAnchor constraintEqualToAnchor:self.panelView.trailingAnchor constant:-14.0],

        [self.statusLabel.topAnchor constraintEqualToAnchor:self.titleLabel.bottomAnchor constant:6.0],
        [self.statusLabel.leadingAnchor constraintEqualToAnchor:self.panelView.leadingAnchor constant:14.0],
        [self.statusLabel.trailingAnchor constraintEqualToAnchor:self.panelView.trailingAnchor constant:-14.0],

        [buttons.topAnchor constraintEqualToAnchor:self.statusLabel.bottomAnchor constant:10.0],
        [buttons.leadingAnchor constraintEqualToAnchor:self.panelView.leadingAnchor constant:14.0],
        [buttons.trailingAnchor constraintLessThanOrEqualToAnchor:self.panelView.trailingAnchor constant:-14.0],

        [self.logView.topAnchor constraintEqualToAnchor:buttons.bottomAnchor constant:10.0],
        [self.logView.leadingAnchor constraintEqualToAnchor:self.panelView.leadingAnchor constant:14.0],
        [self.logView.trailingAnchor constraintEqualToAnchor:self.panelView.trailingAnchor constant:-14.0],
        [self.logView.bottomAnchor constraintEqualToAnchor:self.panelView.bottomAnchor constant:-14.0],
        [self.logView.heightAnchor constraintGreaterThanOrEqualToConstant:220.0],

        [self.showButton.topAnchor constraintEqualToAnchor:safe.topAnchor constant:16.0],
        [self.showButton.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-16.0]
    ]];
}

- (void)handleRefresh {
    if (self.onRefresh) {
        self.onRefresh();
    }
}

- (void)handleMapJit {
    if (self.onMapJit) {
        self.onMapJit();
    }
}

- (void)handleJit26 {
    if (self.onJit26) {
        self.onJit26();
    }
}

- (void)handleCopy {
    UIPasteboard.generalPasteboard.string = self.logBuffer ?: @"";
    hud_log("[HUD] Copied diagnostic log to clipboard.");
}

- (void)handleHide {
    self.panelView.hidden = YES;
    self.showButton.hidden = NO;
}

- (void)handleShow {
    self.panelView.hidden = NO;
    self.showButton.hidden = YES;
}

- (void)appendLogLine:(NSString *)line {
    [self.logBuffer appendString:line];
    [self.logBuffer appendString:@"\n"];
    if (self.logBuffer.length > 16384) {
        NSRange trim = NSMakeRange(0, self.logBuffer.length - 12288);
        [self.logBuffer deleteCharactersInRange:trim];
    }
    self.logView.text = self.logBuffer;
    if (self.logView.text.length > 0) {
        NSRange endRange = NSMakeRange(self.logView.text.length - 1, 1);
        [self.logView scrollRangeToVisible:endRange];
    }
}

@end

void hud_attach_to_uikit_window(
    void *ui_window_ptr,
    hud_action_cb on_refresh,
    hud_action_cb on_map_jit,
    hud_action_cb on_jit26
) {
    if (!ui_window_ptr) {
        return;
    }
    UIWindow *window = (__bridge UIWindow *)ui_window_ptr;
    dispatch_block_t setup = ^{
        g_hud = [[TMLHudController alloc] init];
        g_hud.onRefresh = on_refresh;
        g_hud.onMapJit = on_map_jit;
        g_hud.onJit26 = on_jit26;
        [g_hud attachToWindow:window];
    };
    if ([NSThread isMainThread]) {
        setup();
    } else {
        dispatch_sync(dispatch_get_main_queue(), setup);
    }
}

void hud_log(const char *line) {
    if (!line) {
        return;
    }
    fprintf(stderr, "%s\n", line);
    NSString *str = [NSString stringWithUTF8String:line] ?: @"(invalid utf8)";
    NSLog(@"%@", str);
    if (!g_hud) {
        return;
    }
    dispatch_block_t block = ^{
        [g_hud appendLogLine:str];
    };
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

void hud_update_gamepad_status(const char *status_line, float norm_x, float norm_y, bool pressed) {
    if (!g_hud || !status_line) {
        return;
    }
    NSString *status = [NSString stringWithUTF8String:status_line] ?: @"";
    dispatch_block_t block = ^{
        g_hud.statusLabel.text = status;
        UIView *host = g_hud.rootView;
        if (host && host.bounds.size.width > 0 && host.bounds.size.height > 0) {
            CGFloat cx = (0.5 + 0.42 * norm_x) * host.bounds.size.width;
            CGFloat cy = (0.5 + 0.42 * norm_y) * host.bounds.size.height;
            g_hud.cursorDot.center = CGPointMake(cx, cy);
            g_hud.cursorDot.backgroundColor = pressed
                ? [UIColor colorWithRed:1.0 green:0.35 blue:0.30 alpha:0.95]
                : [UIColor colorWithRed:0.15 green:0.90 blue:0.95 alpha:0.90];
        }
    };
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

void hud_get_ios_info(char *os_ver, size_t os_len, char *docs_dir, size_t docs_len) {
    @autoreleasepool {
        if (os_ver && os_len > 0) {
            NSString *ver = UIDevice.currentDevice.systemVersion ?: @"unknown";
            snprintf(os_ver, os_len, "%s", ver.UTF8String);
        }
        if (docs_dir && docs_len > 0) {
            NSArray<NSString *> *paths = NSSearchPathForDirectoriesInDomains(
                NSDocumentDirectory,
                NSUserDomainMask,
                YES
            );
            NSString *dir = paths.firstObject ?: @"(none)";
            snprintf(docs_dir, docs_len, "%s", dir.UTF8String);
        }
    }
}

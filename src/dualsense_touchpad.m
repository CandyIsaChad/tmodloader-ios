#import <UIKit/UIKit.h>
#import <GameController/GameController.h>
#import <QuartzCore/QuartzCore.h>
#include <math.h>

__attribute__((visibility("default")))
void tml_get_native_screen_pixels(int *out_w, int *out_h, float *out_scale)
{
    @autoreleasepool {
        UIScreen *screen = [UIScreen mainScreen];
        CGRect nativeBounds = screen ? screen.nativeBounds : CGRectZero;
        double scale = screen ? (double)screen.nativeScale : 2.0;
        if (nativeBounds.size.width <= 0.0 || nativeBounds.size.height <= 0.0) {
            CGRect bounds = screen ? screen.bounds : CGRectMake(0, 0, 1376, 1032);
            double s = screen && screen.scale > 0.0 ? (double)screen.scale : 2.0;
            nativeBounds.size.width = bounds.size.width * s;
            nativeBounds.size.height = bounds.size.height * s;
            scale = s;
        }
        int w = (int)lrint(fmax(nativeBounds.size.width, nativeBounds.size.height));
        int h = (int)lrint(fmin(nativeBounds.size.width, nativeBounds.size.height));
        if (out_w) {
            *out_w = w;
        }
        if (out_h) {
            *out_h = h;
        }
        if (out_scale) {
            *out_scale = (float)(scale > 0.0 ? scale : 1.0);
        }
    }
}

__attribute__((visibility("default")))
int tml_dualsense_poll_touchpad(float *out_dx, float *out_dy, int *out_left, int *out_right, int *out_touching)
{
    static BOOL s_wasTouching = NO;
    static BOOL s_secondarySeen = NO;
    static BOOL s_clickedDuringTouch = NO;
    static float s_prevX = 0.0f;
    static float s_prevY = 0.0f;
    static float s_lastTouchX = 0.0f;
    static double s_touchDownTime = 0.0;
    static float s_totalTravel = 0.0f;
    static int s_tapLeftFrames = 0;
    static int s_tapRightFrames = 0;

    float dx = 0.0f;
    float dy = 0.0f;
    int left = 0;
    int right = 0;
    int touching = 0;
    int found = 0;

    @autoreleasepool {
        GCControllerDirectionPad *primaryPad = nil;
        GCControllerDirectionPad *secondaryPad = nil;
        GCControllerButtonInput *padButton = nil;

        for (GCController *controller in [GCController controllers]) {
            GCExtendedGamepad *ext = controller.extendedGamepad;
            if (!ext) {
                continue;
            }
            if (@available(iOS 14.5, *)) {
                if ([ext isKindOfClass:[GCDualSenseGamepad class]]) {
                    GCDualSenseGamepad *ds = (GCDualSenseGamepad *)ext;
                    primaryPad = ds.touchpadPrimary;
                    secondaryPad = ds.touchpadSecondary;
                    padButton = ds.touchpadButton;
                    found = 1;
                    break;
                }
            }
            if (@available(iOS 14.0, *)) {
                if ([ext isKindOfClass:[GCDualShockGamepad class]]) {
                    GCDualShockGamepad *ds4 = (GCDualShockGamepad *)ext;
                    primaryPad = ds4.touchpadPrimary;
                    secondaryPad = ds4.touchpadSecondary;
                    padButton = ds4.touchpadButton;
                    found = 1;
                    break;
                }
            }
        }

        if (found) {
            float px = primaryPad ? primaryPad.xAxis.value : 0.0f;
            float py = primaryPad ? primaryPad.yAxis.value : 0.0f;
            float sx = secondaryPad ? secondaryPad.xAxis.value : 0.0f;
            float sy = secondaryPad ? secondaryPad.yAxis.value : 0.0f;
            BOOL pressed = padButton ? padButton.isPressed : NO;

            BOOL primaryDown = (fabsf(px) > 0.0005f || fabsf(py) > 0.0005f);
            BOOL secondaryDown = (fabsf(sx) > 0.0005f || fabsf(sy) > 0.0005f);

            if (primaryDown) {
                touching = 1;
                if (!s_wasTouching) {
                    s_wasTouching = YES;
                    s_secondarySeen = secondaryDown;
                    s_clickedDuringTouch = NO;
                    s_prevX = px;
                    s_prevY = py;
                    s_lastTouchX = px;
                    s_touchDownTime = CACurrentMediaTime();
                    s_totalTravel = 0.0f;
                } else {
                    if (secondaryDown) {
                        s_secondarySeen = YES;
                    }
                    float rawDx = px - s_prevX;
                    float rawDy = -(py - s_prevY);
                    if (fabsf(rawDx) <= 0.5f && fabsf(rawDy) <= 0.5f) {
                        float mag = hypotf(rawDx, rawDy);
                        s_totalTravel += mag;
                        float accel = 1.0f + fminf(mag * 8.0f, 1.4f);
                        float scale = 780.0f * accel;
                        dx = rawDx * scale;
                        dy = rawDy * scale;
                    }
                    s_prevX = px;
                    s_prevY = py;
                    s_lastTouchX = px;
                }
            } else if (s_wasTouching) {
                double duration = CACurrentMediaTime() - s_touchDownTime;
                if (!s_clickedDuringTouch && duration < 0.22 && s_totalTravel < 0.06f) {
                    if (s_secondarySeen) {
                        s_tapRightFrames = 3;
                    } else {
                        s_tapLeftFrames = 3;
                    }
                }
                s_wasTouching = NO;
                s_secondarySeen = NO;
                s_clickedDuringTouch = NO;
            }

            if (pressed) {
                s_clickedDuringTouch = YES;
                if (secondaryDown || s_lastTouchX > 0.35f) {
                    right = 1;
                } else {
                    left = 1;
                }
            }

            if (s_tapLeftFrames > 0) {
                left = 1;
                s_tapLeftFrames--;
            }
            if (s_tapRightFrames > 0) {
                right = 1;
                s_tapRightFrames--;
            }
        } else {
            s_wasTouching = NO;
            s_secondarySeen = NO;
            s_clickedDuringTouch = NO;
            s_tapLeftFrames = 0;
            s_tapRightFrames = 0;
        }
    }

    if (out_dx) {
        *out_dx = dx;
    }
    if (out_dy) {
        *out_dy = dy;
    }
    if (out_left) {
        *out_left = left;
    }
    if (out_right) {
        *out_right = right;
    }
    if (out_touching) {
        *out_touching = touching;
    }
    return found;
}

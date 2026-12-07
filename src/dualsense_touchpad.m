#import <UIKit/UIKit.h>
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

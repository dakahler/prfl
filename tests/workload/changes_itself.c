// A program that changes its own code after loading it, as some copy protection does. macOS stops other programs with
// the hardened runtime when they read such code, unless they have an entitlement for it.
// Build it twice: as a library with -dynamiclib -DLIBRARY, and as a program that gets the path of the library.
#ifdef LIBRARY
int own(void) { return 1; }
#else
#include <dlfcn.h>
#include <mach/mach.h>
#include <time.h>

int main(int argc, char **argv)
{
    Dl_info info;
    void *library = dlopen(argv[1], RTLD_NOW);
    if (!library || !dladdr(dlsym(library, "own"), &info)) return 1;
    char *page = info.dli_fbase;
    if (vm_protect(mach_task_self(), (vm_address_t)page, vm_page_size, 0, VM_PROT_READ | VM_PROT_WRITE | VM_PROT_COPY)) return 2;
    page[vm_page_size - 1] ^= 1;
    if (vm_protect(mach_task_self(), (vm_address_t)page, vm_page_size, 0, VM_PROT_READ | VM_PROT_EXECUTE)) return 3;
    volatile double sum = 0;
    for (time_t end = time(0) + 20; time(0) < end;) sum += 1;
    return 0;
}
#endif

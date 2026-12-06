/* The game's assembly (MENHIR_SCRIPTS_DLL builds): the scripts and the scripting runtime (Engine/Scripting/src, with
   miniaudio) are not compiled into the player but into GameAssembly.dll (.so, .dylib) next to it, as in a Unity
   build. This file loads it when the game starts and gives mh_scripts.c the six functions the runtime exports
   (declared in menhir.h) as function pointers of the same names. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <menhir_abi.h>

#ifdef _WIN32
#define MH_ASSEMBLY_NAME "GameAssembly.dll"
/* kernel32's, declared here so that windows.h (which defines near and far) stays out of the player. */
extern void *mh_os_load(const char *path) __asm__("LoadLibraryA");
extern void *mh_os_symbol(void *module, const char *name) __asm__("GetProcAddress");
#else
#include <dlfcn.h>
#ifdef __APPLE__
#define MH_ASSEMBLY_NAME "GameAssembly.dylib"
#else
#define MH_ASSEMBLY_NAME "GameAssembly.so"
#endif
static void *mh_os_load(const char *path) { return dlopen(path, RTLD_NOW | RTLD_LOCAL); }
static void *mh_os_symbol(void *module, const char *name) { return dlsym(module, name); }
#endif

static void (*mh_bind)(const mh_api *api);
static int32_t (*mh_script_type_count)(void);
static const mh_script_type *(*mh_script_type_at)(int32_t index);
static void (*mh_runtime_update)(void);
static void (*mh_runtime_fixed_step)(void);
static void (*mh_runtime_shutdown)(void);

/* The assembly next to the executable (argv0's folder), or on the system's library path when that does not load. */
static void mh_assembly_load(const char *argv0)
{
    const char *slash = strrchr(argv0, '/');
#ifdef _WIN32
    const char *backslash = strrchr(argv0, '\\');
    if (backslash && (!slash || backslash > slash))
        slash = backslash;
#endif
    size_t dir = slash ? (size_t)(slash - argv0 + 1) : 0;
    char *path = malloc(dir + strlen(MH_ASSEMBLY_NAME) + 1);
    if (!path)
        exit(1);
    memcpy(path, argv0, dir);
    strcpy(path + dir, MH_ASSEMBLY_NAME);

    void *module = mh_os_load(path);
#ifndef _WIN32
    if (!module && dir == 0) /* started from its own folder through the PATH: look next to it */
        module = mh_os_load("./" MH_ASSEMBLY_NAME);
#endif
    if (!module) {
        fprintf(stderr, "menhir: cannot load %s (the game's scripts): is it next to the executable?\n", path);
        exit(1);
    }
    free(path);

#define MH_LOAD(name) \
    do { \
        *(void **)&name = mh_os_symbol(module, #name); \
        if (!name) { \
            fprintf(stderr, "menhir: " MH_ASSEMBLY_NAME " does not export %s\n", #name); \
            exit(1); \
        } \
    } while (0)
    MH_LOAD(mh_bind);
    MH_LOAD(mh_script_type_count);
    MH_LOAD(mh_script_type_at);
    MH_LOAD(mh_runtime_update);
    MH_LOAD(mh_runtime_fixed_step);
    MH_LOAD(mh_runtime_shutdown);
#undef MH_LOAD
}

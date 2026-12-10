#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>
#include <stddef.h>

typedef struct libfsapfs_container libfsapfs_container_t;
typedef struct libfsapfs_volume libfsapfs_volume_t;
typedef struct libfsapfs_file_entry libfsapfs_file_entry_t;
typedef void libfsapfs_error_t;
typedef void libbfio_handle_t;
extern int libbfio_file_range_initialize(libbfio_handle_t **, libfsapfs_error_t **);
extern int libbfio_file_range_set_name_wide(libbfio_handle_t *, const wchar_t *, size_t, libfsapfs_error_t **);
extern int libbfio_file_range_set(libbfio_handle_t *, int64_t, uint64_t, libfsapfs_error_t **);
extern int libbfio_handle_free(libbfio_handle_t **, libfsapfs_error_t **);
extern int libfsapfs_container_initialize(libfsapfs_container_t **, libfsapfs_error_t **);
extern int libfsapfs_container_open_file_io_handle(libfsapfs_container_t *, libbfio_handle_t *, int, libfsapfs_error_t **);
extern int libfsapfs_container_close(libfsapfs_container_t *, libfsapfs_error_t **);
extern int libfsapfs_container_free(libfsapfs_container_t **, libfsapfs_error_t **);
extern int libfsapfs_container_get_number_of_volumes(libfsapfs_container_t *, int *, libfsapfs_error_t **);
extern int libfsapfs_container_get_volume_by_index(libfsapfs_container_t *, int, libfsapfs_volume_t **, libfsapfs_error_t **);
extern int libfsapfs_volume_free(libfsapfs_volume_t **, libfsapfs_error_t **);
extern int libfsapfs_volume_is_locked(libfsapfs_volume_t *, libfsapfs_error_t **);
extern int libfsapfs_volume_get_size(libfsapfs_volume_t *, uint64_t *, libfsapfs_error_t **);
extern int libfsapfs_volume_get_utf16_name_size(libfsapfs_volume_t *, size_t *, libfsapfs_error_t **);
extern int libfsapfs_volume_get_utf16_name(libfsapfs_volume_t *, uint16_t *, size_t, libfsapfs_error_t **);
extern int libfsapfs_volume_get_root_directory(libfsapfs_volume_t *, libfsapfs_file_entry_t **, libfsapfs_error_t **);
extern int libfsapfs_volume_get_file_entry_by_utf16_path(libfsapfs_volume_t *, const uint16_t *, size_t, libfsapfs_file_entry_t **, libfsapfs_error_t **);
extern int libfsapfs_file_entry_free(libfsapfs_file_entry_t **, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_utf16_name_size(libfsapfs_file_entry_t *, size_t *, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_utf16_name(libfsapfs_file_entry_t *, uint16_t *, size_t, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_file_mode(libfsapfs_file_entry_t *, uint16_t *, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_size(libfsapfs_file_entry_t *, uint64_t *, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_number_of_sub_file_entries(libfsapfs_file_entry_t *, int *, libfsapfs_error_t **);
extern int libfsapfs_file_entry_get_sub_file_entry_by_index(libfsapfs_file_entry_t *, int, libfsapfs_file_entry_t **, libfsapfs_error_t **);
extern intptr_t libfsapfs_file_entry_read_buffer_at_offset(libfsapfs_file_entry_t *, void *, size_t, int64_t, libfsapfs_error_t **);
extern int libfsapfs_error_sprint(libfsapfs_error_t *, char *, size_t);
extern void libfsapfs_error_free(libfsapfs_error_t **);

typedef struct fsapfs_session {
    libfsapfs_container_t *container;
    libbfio_handle_t *file_io_handle;
} fsapfs_session_t;

#define EXPORT __declspec(dllexport)

EXPORT int fsapfs_session_open(const wchar_t *filename, int64_t offset, fsapfs_session_t **session, libfsapfs_error_t **error) {
    fsapfs_session_t *new_session = NULL;
    size_t filename_length = 0;
    if (filename == NULL || session == NULL) return -1;
    filename_length = wcslen(filename);
    new_session = (fsapfs_session_t *)calloc(1, sizeof(fsapfs_session_t));
    if (new_session == NULL) return -1;
    if (libbfio_file_range_initialize(&(new_session->file_io_handle), error) != 1 ||
        libbfio_file_range_set_name_wide(new_session->file_io_handle, filename, filename_length, error) != 1 ||
        libbfio_file_range_set(new_session->file_io_handle, offset, 0, error) != 1 ||
        libfsapfs_container_initialize(&(new_session->container), error) != 1 ||
        libfsapfs_container_open_file_io_handle(new_session->container, new_session->file_io_handle, 1, error) != 1) {
        if (new_session->container != NULL) libfsapfs_container_free(&(new_session->container), NULL);
        if (new_session->file_io_handle != NULL) libbfio_handle_free(&(new_session->file_io_handle), NULL);
        free(new_session);
        return -1;
    }
    *session = new_session;
    return 1;
}

EXPORT int fsapfs_session_close(fsapfs_session_t **session, libfsapfs_error_t **error) {
    int result = 1;
    if (session == NULL || *session == NULL) return 1;
    if ((*session)->container != NULL && libfsapfs_container_close((*session)->container, error) != 0) result = -1;
    if ((*session)->container != NULL && libfsapfs_container_free(&((*session)->container), error) != 1) result = -1;
    if ((*session)->file_io_handle != NULL && libbfio_handle_free(&((*session)->file_io_handle), error) != 1) result = -1;
    free(*session);
    *session = NULL;
    return result;
}

EXPORT int fsapfs_session_get_number_of_volumes(fsapfs_session_t *session, int *count, libfsapfs_error_t **error) {
    return session == NULL ? -1 : libfsapfs_container_get_number_of_volumes(session->container, count, error);
}

EXPORT int fsapfs_session_get_volume(fsapfs_session_t *session, int index, libfsapfs_volume_t **volume, libfsapfs_error_t **error) {
    return session == NULL ? -1 : libfsapfs_container_get_volume_by_index(session->container, index, volume, error);
}

EXPORT int fsapfs_volume_free(libfsapfs_volume_t **value, libfsapfs_error_t **error) { return libfsapfs_volume_free(value, error); }
EXPORT int fsapfs_volume_is_locked(libfsapfs_volume_t *value, libfsapfs_error_t **error) { return libfsapfs_volume_is_locked(value, error); }
EXPORT int fsapfs_volume_get_size(libfsapfs_volume_t *value, uint64_t *size, libfsapfs_error_t **error) { return libfsapfs_volume_get_size(value, size, error); }
EXPORT int fsapfs_volume_get_utf16_name_size(libfsapfs_volume_t *value, size_t *size, libfsapfs_error_t **error) { return libfsapfs_volume_get_utf16_name_size(value, size, error); }
EXPORT int fsapfs_volume_get_utf16_name(libfsapfs_volume_t *value, uint16_t *name, size_t size, libfsapfs_error_t **error) { return libfsapfs_volume_get_utf16_name(value, name, size, error); }
EXPORT int fsapfs_volume_get_root_directory(libfsapfs_volume_t *value, libfsapfs_file_entry_t **entry, libfsapfs_error_t **error) { return libfsapfs_volume_get_root_directory(value, entry, error); }
EXPORT int fsapfs_volume_get_entry_by_utf16_path(libfsapfs_volume_t *value, const uint16_t *path, size_t length, libfsapfs_file_entry_t **entry, libfsapfs_error_t **error) { return libfsapfs_volume_get_file_entry_by_utf16_path(value, path, length, entry, error); }

EXPORT int fsapfs_entry_free(libfsapfs_file_entry_t **value, libfsapfs_error_t **error) { return libfsapfs_file_entry_free(value, error); }
EXPORT int fsapfs_entry_get_utf16_name_size(libfsapfs_file_entry_t *value, size_t *size, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_utf16_name_size(value, size, error); }
EXPORT int fsapfs_entry_get_utf16_name(libfsapfs_file_entry_t *value, uint16_t *name, size_t size, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_utf16_name(value, name, size, error); }
EXPORT int fsapfs_entry_get_mode(libfsapfs_file_entry_t *value, uint16_t *mode, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_file_mode(value, mode, error); }
EXPORT int fsapfs_entry_get_size(libfsapfs_file_entry_t *value, uint64_t *size, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_size(value, size, error); }
EXPORT int fsapfs_entry_get_child_count(libfsapfs_file_entry_t *value, int *count, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_number_of_sub_file_entries(value, count, error); }
EXPORT int fsapfs_entry_get_child(libfsapfs_file_entry_t *value, int index, libfsapfs_file_entry_t **child, libfsapfs_error_t **error) { return libfsapfs_file_entry_get_sub_file_entry_by_index(value, index, child, error); }
EXPORT intptr_t fsapfs_entry_read(libfsapfs_file_entry_t *value, void *buffer, size_t size, int64_t offset, libfsapfs_error_t **error) { return (intptr_t)libfsapfs_file_entry_read_buffer_at_offset(value, buffer, size, offset, error); }

EXPORT int fsapfs_error_message(libfsapfs_error_t *error, char *buffer, size_t size) { return libfsapfs_error_sprint(error, buffer, size); }
EXPORT void fsapfs_error_free(libfsapfs_error_t **error) { libfsapfs_error_free(error); }

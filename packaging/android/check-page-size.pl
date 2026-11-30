#!/usr/bin/env perl
# Проверка нативных файлов APK на совместимость со страницами памяти 16 КБ.
#
#   perl packaging/android/check-page-size.pl CVPN.Android/natives/arm64-v8a/*.so
#
# На устройствах с ядром на страницах 16 КБ (Android 15+) загрузчик отображает
# сегменты ELF в память целыми страницами. Сегмент PT_LOAD годится, если его
# выравнивание (p_align) не меньше 16 КБ, а адрес и смещение в файле совпадают
# по модулю 16 КБ. Иначе библиотека не загрузится, а исполняемый файл не запустится.
#
# Код выхода 1, если хотя бы один файл не подходит. Нужен только perl - есть
# и в Git для Windows, и на раннерах GitHub.

use strict;
use warnings;

my $PAGE = 16 * 1024;
my $bad  = 0;

die "usage: check-page-size.pl file.so...\n" unless @ARGV;

for my $path (@ARGV) {
    open my $fh, '<:raw', $path or die "$path: $!\n";
    local $/;
    my $elf = <$fh>;
    close $fh;

    if (substr($elf, 0, 4) ne "\x7fELF" || ord(substr($elf, 4, 1)) != 2 || ord(substr($elf, 5, 1)) != 1) {
        print "SKIP  $path: not a 64-bit little-endian ELF\n";
        next;
    }

    my $phoff  = unpack 'Q<', substr($elf, 0x20, 8);
    my $phsize = unpack 'v',  substr($elf, 0x36, 2);
    my $phnum  = unpack 'v',  substr($elf, 0x38, 2);

    my @problems;
    my $min = 0;
    for my $i (0 .. $phnum - 1) {
        my ($type, undef, $offset, $vaddr, undef, undef, undef, $align) =
            unpack 'V V Q< Q< Q< Q< Q< Q<', substr($elf, $phoff + $i * $phsize, $phsize);
        next unless $type == 1;    # PT_LOAD

        $min = $align if !$min || $align < $min;
        push @problems, sprintf('segment %d: align 0x%x', $i, $align) if $align < $PAGE;
        push @problems, sprintf('segment %d: vaddr 0x%x and offset 0x%x differ mod 16 KB', $i, $vaddr, $offset)
            if ($vaddr - $offset) % $PAGE;
    }

    if (@problems) {
        $bad = 1;
        printf "FAIL  %s (min align 0x%x)\n", $path, $min;
        print "      $_\n" for @problems;
    }
    else {
        printf "OK    %s (min align 0x%x)\n", $path, $min;
    }
}

exit $bad;

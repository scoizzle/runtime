// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "gcinternal.h"

#ifdef SERVER_GC
namespace SVR
{
#else // SERVER_GC
namespace WKS
{
#endif // SERVER_GC

allocator::allocator (unsigned int num_b, int fbb, alloc_list* b, int gen)
{
    assert (num_b < MAX_BUCKET_COUNT);
    num_buckets = num_b;
    first_bucket_bits = fbb;
    buckets = b;
    gen_number = gen;
}

alloc_list& allocator::alloc_list_of (unsigned int bn)
{
    assert (bn < num_buckets);
    if (bn == 0)
        return first_bucket;
    else
        return buckets [bn-1];
}

size_t& allocator::alloc_list_damage_count_of (unsigned int bn)
{
    assert (bn < num_buckets);
    if (bn == 0)
        return first_bucket.alloc_list_damage_count();
    else
        return buckets [bn-1].alloc_list_damage_count();
}

void allocator::unlink_item (unsigned int bn, uint8_t* item, uint8_t* prev_item, BOOL use_undo_p)
{
    alloc_list* al = &alloc_list_of (bn);
    uint8_t* next_item = free_list_slot(item);

#ifdef DOUBLY_LINKED_FL
    // if repair_list is TRUE yet use_undo_p is FALSE, it means we do need to make sure
    // this item does not look like it's on the free list as we will not have a chance to
    // do that later.
    BOOL repair_list = !discard_if_no_fit_p ();
#endif //DOUBLY_LINKED_FL

    if (prev_item)
    {
        if (use_undo_p && (free_list_undo (prev_item) == UNDO_EMPTY))
        {
            assert (item == free_list_slot (prev_item));
            free_list_undo (prev_item) = item;
            alloc_list_damage_count_of (bn)++;
        }

        free_list_slot (prev_item) = next_item;
    }
    else
    {
        al->alloc_list_head() = next_item;
    }
    if (al->alloc_list_tail() == item)
    {
        al->alloc_list_tail() = prev_item;
    }

#ifdef DOUBLY_LINKED_FL
    if (repair_list)
    {
        if (!use_undo_p)
        {
            free_list_prev (item) = PREV_EMPTY;
        }
    }

    if (gen_number == max_generation)
    {
        dprintf (3, ("[g%2d, b%2d]UL: %p->%p->%p (h: %p, t: %p)",
            gen_number, bn, free_list_prev (item), item, free_list_slot (item),
            al->alloc_list_head(), al->alloc_list_tail()));
        dprintf (3, ("[g%2d, b%2d]UL: exit, h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, bn,
            (al->alloc_list_head() ? free_list_slot (al->alloc_list_head()) : 0),
            (al->alloc_list_head() ? free_list_prev (al->alloc_list_head()) : 0),
            (al->alloc_list_tail() ? free_list_slot (al->alloc_list_tail()) : 0),
            (al->alloc_list_tail() ? free_list_prev (al->alloc_list_tail()) : 0)));
    }
#endif //DOUBLY_LINKED_FL

    if (al->alloc_list_head() == 0)
    {
        assert (al->alloc_list_tail() == 0);
    }
}

#ifdef DOUBLY_LINKED_FL
void allocator::unlink_item_no_undo (unsigned int bn, uint8_t* item)
{
    alloc_list* al = &alloc_list_of (bn);

    uint8_t* next_item = free_list_slot (item);
    uint8_t* prev_item = free_list_prev (item);

#ifdef FL_VERIFICATION
    {
        uint8_t* start = al->alloc_list_head();
        BOOL found_p = FALSE;
        while (start)
        {
            if (start == item)
            {
                found_p = TRUE;
                break;
            }

            start = free_list_slot (start);
        }

        if (!found_p)
        {
            dprintf (1, ("could not find %p in b%d!!!", item, a_l_number));
            FATAL_GC_ERROR();
        }
    }
#endif //FL_VERIFICATION

    if (prev_item)
    {
        free_list_slot (prev_item) = next_item;
    }
    else
    {
        al->alloc_list_head() = next_item;
    }

    if (next_item)
    {
        free_list_prev (next_item) = prev_item;
    }

    if (al->alloc_list_tail() == item)
    {
        al->alloc_list_tail() = prev_item;
    }

    free_list_prev (item) = PREV_EMPTY;

    if (gen_number == max_generation)
    {
        dprintf (3333, ("[g%2d, b%2d]ULN: %p->%p->%p (h: %p, t: %p)",
            gen_number, bn, free_list_prev (item), item, free_list_slot (item),
            al->alloc_list_head(), al->alloc_list_tail()));
        dprintf (3333, ("[g%2d, b%2d]ULN: exit: h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, bn,
            (al->alloc_list_head() ? free_list_slot (al->alloc_list_head()) : 0),
            (al->alloc_list_head() ? free_list_prev (al->alloc_list_head()) : 0),
            (al->alloc_list_tail() ? free_list_slot (al->alloc_list_tail()) : 0),
            (al->alloc_list_tail() ? free_list_prev (al->alloc_list_tail()) : 0)));
    }
}

void allocator::unlink_item_no_undo (uint8_t* item, size_t size)
{
    unsigned int bn = first_suitable_bucket (size);
    unlink_item_no_undo (bn, item);
}

void allocator::unlink_item_no_undo_added (unsigned int bn, uint8_t* item, uint8_t* previous_item)
{
    alloc_list* al = &alloc_list_of (bn);

    uint8_t* next_item = free_list_slot (item);
    uint8_t* prev_item = free_list_prev (item);

    assert (prev_item == previous_item);

    if (prev_item)
    {
        free_list_slot (prev_item) = next_item;
    }
    else
    {
        al->added_alloc_list_head() = next_item;
    }

    if (next_item)
    {
        free_list_prev (next_item) = prev_item;
    }

    if (al->added_alloc_list_tail() == item)
    {
        al->added_alloc_list_tail() = prev_item;
    }

    free_list_prev (item) = PREV_EMPTY;

    if (gen_number == max_generation)
    {
        dprintf (3333, ("[g%2d, b%2d]ULNA: %p->%p->%p (h: %p, t: %p)",
            gen_number, bn, free_list_prev (item), item, free_list_slot (item),
            al->added_alloc_list_head(), al->added_alloc_list_tail()));
        dprintf (3333, ("[g%2d, b%2d]ULNA: exit: h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, bn,
            (al->added_alloc_list_head() ? free_list_slot (al->added_alloc_list_head()) : 0),
            (al->added_alloc_list_head() ? free_list_prev (al->added_alloc_list_head()) : 0),
            (al->added_alloc_list_tail() ? free_list_slot (al->added_alloc_list_tail()) : 0),
            (al->added_alloc_list_tail() ? free_list_prev (al->added_alloc_list_tail()) : 0)));
    }
}

int allocator::thread_item_front_added (uint8_t* item, size_t size)
{
    unsigned int a_l_number = first_suitable_bucket (size);
    alloc_list* al = &alloc_list_of (a_l_number);

    free_list_slot (item) = al->added_alloc_list_head();
    free_list_prev (item) = 0;
    // this list's UNDO is not useful.
    free_list_undo (item) = UNDO_EMPTY;

    if (al->added_alloc_list_head() != 0)
    {
        free_list_prev (al->added_alloc_list_head()) = item;
    }

    al->added_alloc_list_head() = item;

    if (al->added_alloc_list_tail() == 0)
    {
        al->added_alloc_list_tail() = item;
    }

    if (gen_number == max_generation)
    {
        dprintf (3333, ("[g%2d, b%2d]TFFA: exit: %p->%p->%p (h: %p, t: %p)",
            gen_number, a_l_number,
            free_list_prev (item), item, free_list_slot (item),
            al->added_alloc_list_head(), al->added_alloc_list_tail()));
        dprintf (3333, ("[g%2d, b%2d]TFFA: h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, a_l_number,
            (al->added_alloc_list_head() ? free_list_slot (al->added_alloc_list_head()) : 0),
            (al->added_alloc_list_head() ? free_list_prev (al->added_alloc_list_head()) : 0),
            (al->added_alloc_list_tail() ? free_list_slot (al->added_alloc_list_tail()) : 0),
            (al->added_alloc_list_tail() ? free_list_prev (al->added_alloc_list_tail()) : 0)));
    }

    return a_l_number;
}
#endif //DOUBLY_LINKED_FL

#ifdef DYNAMIC_HEAP_COUNT
// This counts the total fl items, and print out the ones whose heap != this_hp
void allocator::count_items (gc_heap* this_hp, size_t* fl_items_count, size_t* fl_items_for_oh_count)
{
    uint64_t start_us = GetHighPrecisionTimeStamp();
    uint64_t end_us = 0;

    int align_const = get_alignment_constant (gen_number == max_generation);
    size_t num_fl_items = 0;
    // items whose heap != this_hp
    size_t num_fl_items_for_oh = 0;

    for (unsigned int i = 0; i < num_buckets; i++)
    {
        uint8_t* free_item = alloc_list_head_of (i);
        while (free_item)
        {
            assert (((CObjectHeader*)free_item)->IsFree());

            num_fl_items++;
            // Get the heap its region belongs to see if we need to put it back.
            heap_segment* region = gc_heap::region_of (free_item);
            dprintf (3, ("b#%2d FL %p region %zx heap %d -> %d",
                i, free_item, (size_t)region, this_hp->heap_number, region->heap->heap_number));
            if (region->heap != this_hp)
            {
                num_fl_items_for_oh++;
            }

            free_item = free_list_slot (free_item);
        }
    }

    end_us = GetHighPrecisionTimeStamp();
    dprintf (3, ("total - %zd items out of %zd items are from a different heap in %" PRIu64 " us",
        num_fl_items_for_oh, num_fl_items, (end_us - start_us)));

    *fl_items_count = num_fl_items;
    *fl_items_for_oh_count = num_fl_items_for_oh;
}

#ifdef DOUBLY_LINKED_FL
void min_fl_list_info::thread_item (uint8_t* item)
{
    free_list_slot (item) = 0;
    free_list_undo (item) = UNDO_EMPTY;
    assert (item != head);

    free_list_prev (item) = tail;

    if (head == 0)
    {
        head = item;
    }
    else
    {
        assert ((free_list_slot(head) != 0) || (tail == head));
        assert (item != tail);
        assert (free_list_slot(tail) == 0);

        free_list_slot (tail) = item;
    }

    tail = item;
}
#endif //DOUBLY_LINKED_FL

void min_fl_list_info::thread_item_no_prev (uint8_t* item)
{
    free_list_slot (item) = 0;
    free_list_undo (item) = UNDO_EMPTY;
    assert (item != head);

    if (head == 0)
    {
        head = item;
    }
    else
    {
        assert ((free_list_slot(head) != 0) || (tail == head));
        assert (item != tail);
        assert (free_list_slot(tail) == 0);

        free_list_slot (tail) = item;
    }

    tail = item;
}

// the min_fl_list array is arranged as chunks of n_heaps min_fl_list_info, the 1st chunk corresponds to the 1st bucket,
// and so on.
void allocator::rethread_items (size_t* num_total_fl_items, size_t* num_total_fl_items_rethreaded, gc_heap* current_heap,
                                min_fl_list_info* min_fl_list, size_t *free_list_space_per_heap, int num_heaps)
{
    uint64_t start_us = GetHighPrecisionTimeStamp();
    uint64_t end_us = 0;

    int align_const = get_alignment_constant (gen_number == max_generation);
    size_t num_fl_items = 0;
    size_t num_fl_items_rethreaded = 0;

    assert (num_buckets <= MAX_BUCKET_COUNT);

    for (unsigned int i = 0; i < num_buckets; i++)
    {
        // Get to the portion that corresponds to beginning of this bucket. We will be filling in entries for heaps
        // we can find FL items for.
        min_fl_list_info* current_bucket_min_fl_list = min_fl_list + (i * num_heaps);

        uint8_t* free_item = alloc_list_head_of (i);
        uint8_t* prev_item = nullptr;
        while (free_item)
        {
            assert (((CObjectHeader*)free_item)->IsFree());

            num_fl_items++;
            // Get the heap its region belongs to see if we need to put it back.
            heap_segment* region = gc_heap::region_of (free_item);
            dprintf (3, ("b#%2d FL %p region %zx heap %d -> %d",
                i, free_item, (size_t)region, current_heap->heap_number, region->heap->heap_number));
            // need to keep track of heap and only check if it's not from our heap!!
            if (region->heap != current_heap)
            {
                num_fl_items_rethreaded++;

                size_t size_o = Align(size (free_item), align_const);
                uint8_t* next_item = free_list_slot (free_item);

                int hn = region->heap->heap_number;
#ifdef DOUBLY_LINKED_FL
                if (is_doubly_linked_p())
                {
                    unlink_item_no_undo (free_item, size_o);
                    current_bucket_min_fl_list[hn].thread_item (free_item);
                }
                else
#endif //DOUBLY_LINKED_FL
                {
                    unlink_item (i, free_item, prev_item, FALSE);
                    current_bucket_min_fl_list[hn].thread_item_no_prev (free_item);
                }
                free_list_space_per_heap[hn] += size_o;

                free_item = next_item;
            }
            else
            {
                prev_item = free_item;
                free_item = free_list_slot (free_item);
            }
        }
    }

    end_us = GetHighPrecisionTimeStamp();
    dprintf (8888, ("h%d total %zd items rethreaded out of %zd items in %" PRIu64 " us (%" PRIu64 "ms)",
        current_heap->heap_number, num_fl_items_rethreaded, num_fl_items, (end_us - start_us), ((end_us - start_us) / 1000)));

    (*num_total_fl_items) += num_fl_items;
    (*num_total_fl_items_rethreaded) += num_fl_items_rethreaded;
}

// merge buckets from min_fl_list to their corresponding buckets to this FL.
void allocator::merge_items (gc_heap* current_heap, int to_num_heaps, int from_num_heaps)
{
    int this_hn = current_heap->heap_number;

    for (unsigned int i = 0; i < num_buckets; i++)
    {
        alloc_list* al = &alloc_list_of (i);
        uint8_t*& head = al->alloc_list_head ();
        uint8_t*& tail = al->alloc_list_tail ();

        for (int other_hn = 0; other_hn < from_num_heaps; other_hn++)
        {
            min_fl_list_info* current_bucket_min_fl_list = gc_heap::g_heaps[other_hn]->min_fl_list + (i * to_num_heaps);

            // get the fl corresponding to the heap we want to merge it onto.
            min_fl_list_info* current_heap_bucket_min_fl_list = &current_bucket_min_fl_list[this_hn];

            uint8_t* head_other_heap = current_heap_bucket_min_fl_list->head;

            if (head_other_heap)
            {
#ifdef DOUBLY_LINKED_FL
                if (is_doubly_linked_p())
                {
                    free_list_prev (head_other_heap) = tail;
                }
#endif //DOUBLY_LINKED_FL

                uint8_t* saved_head = head;
                uint8_t* saved_tail = tail;

                if (head)
                {
                    free_list_slot (tail) = head_other_heap;
                }
                else
                {
                    head = head_other_heap;
                }

                tail = current_heap_bucket_min_fl_list->tail;
            }
        }
    }
}
#endif //DYNAMIC_HEAP_COUNT

void allocator::clear()
{
    for (unsigned int i = 0; i < num_buckets; i++)
    {
        alloc_list_head_of (i) = 0;
        alloc_list_tail_of (i) = 0;
    }
}

//always thread to the end.
void allocator::thread_item (uint8_t* item, size_t size)
{
    unsigned int a_l_number = first_suitable_bucket (size);
    alloc_list* al = &alloc_list_of (a_l_number);
    uint8_t*& head = al->alloc_list_head();
    uint8_t*& tail = al->alloc_list_tail();

    if (al->alloc_list_head() == 0)
    {
        assert (al->alloc_list_tail() == 0);
    }

    free_list_slot (item) = 0;
    free_list_undo (item) = UNDO_EMPTY;
    assert (item != head);

#ifdef DOUBLY_LINKED_FL
    if (gen_number == max_generation)
    {
        free_list_prev (item) = tail;
    }
#endif //DOUBLY_LINKED_FL

    if (head == 0)
    {
        head = item;
    }
    else
    {
        assert ((free_list_slot(head) != 0) || (tail == head));
        assert (item != tail);
        assert (free_list_slot(tail) == 0);

        free_list_slot (tail) = item;
    }

    tail = item;

#ifdef DOUBLY_LINKED_FL
    if (gen_number == max_generation)
    {
        dprintf (3333, ("[g%2d, b%2d]TFE: %p->%p->%p (h: %p, t: %p)",
            gen_number, a_l_number,
            free_list_prev (item), item, free_list_slot (item),
            al->alloc_list_head(), al->alloc_list_tail()));
        dprintf (3333, ("[g%2d, b%2d]TFE: exit: h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, a_l_number,
            (al->alloc_list_head() ? free_list_slot (al->alloc_list_head()) : 0),
            (al->alloc_list_head() ? free_list_prev (al->alloc_list_head()) : 0),
            (al->alloc_list_tail() ? free_list_slot (al->alloc_list_tail()) : 0),
            (al->alloc_list_tail() ? free_list_prev (al->alloc_list_tail()) : 0)));
    }
#endif //DOUBLY_LINKED_FL
}

void allocator::thread_item_front (uint8_t* item, size_t size)
{
    unsigned int a_l_number = first_suitable_bucket (size);
    alloc_list* al = &alloc_list_of (a_l_number);

    if (al->alloc_list_head() == 0)
    {
        assert (al->alloc_list_tail() == 0);
    }

    free_list_slot (item) = al->alloc_list_head();
    free_list_undo (item) = UNDO_EMPTY;

    if (al->alloc_list_tail() == 0)
    {
        assert (al->alloc_list_head() == 0);
        al->alloc_list_tail() = al->alloc_list_head();
    }

#ifdef DOUBLY_LINKED_FL
    if (gen_number == max_generation)
    {
        if (al->alloc_list_head() != 0)
        {
            free_list_prev (al->alloc_list_head()) = item;
        }
    }
#endif //DOUBLY_LINKED_FL

    al->alloc_list_head() = item;
    if (al->alloc_list_tail() == 0)
    {
        al->alloc_list_tail() = item;
    }

#ifdef DOUBLY_LINKED_FL
    if (gen_number == max_generation)
    {
        free_list_prev (item) = 0;

        dprintf (3333, ("[g%2d, b%2d]TFF: exit: %p->%p->%p (h: %p, t: %p)",
            gen_number, a_l_number,
            free_list_prev (item), item, free_list_slot (item),
            al->alloc_list_head(), al->alloc_list_tail()));
        dprintf (3333, ("[g%2d, b%2d]TFF: h->N: %p, h->P: %p, t->N: %p, t->P: %p",
            gen_number, a_l_number,
            (al->alloc_list_head() ? free_list_slot (al->alloc_list_head()) : 0),
            (al->alloc_list_head() ? free_list_prev (al->alloc_list_head()) : 0),
            (al->alloc_list_tail() ? free_list_slot (al->alloc_list_tail()) : 0),
            (al->alloc_list_tail() ? free_list_prev (al->alloc_list_tail()) : 0)));
    }
#endif //DOUBLY_LINKED_FL
}

void allocator::copy_to_alloc_list (alloc_list* toalist)
{
    for (unsigned int i = 0; i < num_buckets; i++)
    {
        toalist [i] = alloc_list_of (i);
#ifdef FL_VERIFICATION
        size_t damage_count = alloc_list_damage_count_of (i);
        // We are only calling this method to copy to an empty list
        // so damage count is always 0
        assert (damage_count == 0);

        uint8_t* free_item = alloc_list_head_of (i);
        size_t count = 0;
        while (free_item)
        {
            count++;
            free_item = free_list_slot (free_item);
        }

        toalist[i].item_count = count;
#endif //FL_VERIFICATION
    }
}

void allocator::copy_from_alloc_list (alloc_list* fromalist)
{
    BOOL repair_list = !discard_if_no_fit_p ();
#ifdef DOUBLY_LINKED_FL
    BOOL bgc_repair_p = FALSE;
    if (gen_number == max_generation)
    {
        bgc_repair_p = TRUE;

        if (alloc_list_damage_count_of (0) != 0)
        {
            GCToOSInterface::DebugBreak();
        }

        uint8_t* b0_head = alloc_list_head_of (0);
        if (b0_head)
        {
            free_list_prev (b0_head) = 0;
        }

        added_alloc_list_head_of (0) = 0;
        added_alloc_list_tail_of (0) = 0;
    }

    unsigned int start_index = (bgc_repair_p ? 1 : 0);
#else
    unsigned int start_index = 0;

#endif //DOUBLY_LINKED_FL

    for (unsigned int i = start_index; i < num_buckets; i++)
    {
        size_t count = alloc_list_damage_count_of (i);

        alloc_list_of (i) = fromalist [i];
        assert (alloc_list_damage_count_of (i) == 0);

        if (repair_list)
        {
            //repair the list
            //new items may have been added during the plan phase
            //items may have been unlinked.
            uint8_t* free_item = alloc_list_head_of (i);

            while (free_item && count)
            {
                assert (((CObjectHeader*)free_item)->IsFree());
                if ((free_list_undo (free_item) != UNDO_EMPTY))
                {
                    count--;

                    free_list_slot (free_item) = free_list_undo (free_item);
                    free_list_undo (free_item) = UNDO_EMPTY;
                }

                free_item = free_list_slot (free_item);
            }

#ifdef DOUBLY_LINKED_FL
            if (bgc_repair_p)
            {
                added_alloc_list_head_of (i) = 0;
                added_alloc_list_tail_of (i) = 0;
            }
#endif //DOUBLY_LINKED_FL

#ifdef FL_VERIFICATION
            free_item = alloc_list_head_of (i);
            size_t item_count = 0;
            while (free_item)
            {
                item_count++;
                free_item = free_list_slot (free_item);
            }

            assert (item_count == alloc_list_of (i).item_count);
#endif //FL_VERIFICATION
        }

#ifdef DEBUG
        uint8_t* tail_item = alloc_list_tail_of (i);
        assert ((tail_item == 0) || (free_list_slot (tail_item) == 0));
#endif
    }
}

void allocator::commit_alloc_list_changes()
{
    BOOL repair_list = !discard_if_no_fit_p ();
#ifdef DOUBLY_LINKED_FL
    BOOL bgc_repair_p = FALSE;
    if (gen_number == max_generation)
    {
        bgc_repair_p = TRUE;
    }
#endif //DOUBLY_LINKED_FL

    if (repair_list)
    {
        for (unsigned int i = 0; i < num_buckets; i++)
        {
            //remove the undo info from list.
            uint8_t* free_item = alloc_list_head_of (i);

#ifdef DOUBLY_LINKED_FL
            if (bgc_repair_p)
            {
                dprintf (3, ("C[b%2d] ENTRY: h: %p t: %p", i,
                    alloc_list_head_of (i), alloc_list_tail_of (i)));
            }

            if (free_item && bgc_repair_p)
            {
                if (free_list_prev (free_item) != 0)
                    free_list_prev (free_item) = 0;
            }
#endif //DOUBLY_LINKED_FL

            size_t count = alloc_list_damage_count_of (i);

            while (free_item && count)
            {
                assert (((CObjectHeader*)free_item)->IsFree());

                if (free_list_undo (free_item) != UNDO_EMPTY)
                {
                    free_list_undo (free_item) = UNDO_EMPTY;

#ifdef DOUBLY_LINKED_FL
                    if (bgc_repair_p)
                    {
                        uint8_t* next_item = free_list_slot (free_item);
                        if (next_item && (free_list_prev (next_item) != free_item))
                            free_list_prev (next_item) = free_item;
                    }
#endif //DOUBLY_LINKED_FL

                    count--;
                }

                free_item = free_list_slot (free_item);
            }

            alloc_list_damage_count_of (i) = 0;

#ifdef DOUBLY_LINKED_FL
            if (bgc_repair_p)
            {
                uint8_t* head = alloc_list_head_of (i);
                uint8_t* tail_added = added_alloc_list_tail_of (i);

                if (tail_added)
                {
                    assert (free_list_slot (tail_added) == 0);

                    if (head)
                    {
                        free_list_slot (tail_added) = head;
                        free_list_prev (head) = tail_added;
                    }
                }

                uint8_t* head_added = added_alloc_list_head_of (i);

                if (head_added)
                {
                    alloc_list_head_of (i) = head_added;
                    uint8_t* final_head = alloc_list_head_of (i);

                    if (alloc_list_tail_of (i) == 0)
                    {
                        alloc_list_tail_of (i) = tail_added;
                    }
                }

                added_alloc_list_head_of (i) = 0;
                added_alloc_list_tail_of (i) = 0;
            }
#endif //DOUBLY_LINKED_FL
        }
    }
}

#ifdef USE_REGIONS
void allocator::thread_sip_fl (heap_segment* region)
{
    uint8_t* region_fl_head = region->free_list_head;
    uint8_t* region_fl_tail = region->free_list_tail;

    if (!region_fl_head)
    {
        assert (!region_fl_tail);
        assert (region->free_list_size == 0);
        return;
    }

    if (num_buckets == 1)
    {
        dprintf (REGIONS_LOG, ("threading gen%d region %p onto gen%d FL",
            heap_segment_gen_num (region), heap_segment_mem (region), gen_number));
        alloc_list* al = &alloc_list_of (0);
        uint8_t*& head = al->alloc_list_head();
        uint8_t*& tail = al->alloc_list_tail();

        if (tail == 0)
        {
            assert (head == 0);
            head = region_fl_head;
        }
        else
        {
            free_list_slot (tail) = region_fl_head;
        }

        tail = region_fl_tail;
    }
    else
    {
        dprintf (REGIONS_LOG, ("threading gen%d region %p onto gen%d bucketed FL",
            heap_segment_gen_num (region), heap_segment_mem (region), gen_number));
        // If we have a bucketed free list we'd need to go through the region's free list.
        uint8_t* region_fl_item = region_fl_head;
        size_t total_free_size = 0;
        while (region_fl_item)
        {
            uint8_t* next_fl_item = free_list_slot (region_fl_item);
            size_t size_item = size (region_fl_item);
            thread_item (region_fl_item, size_item);
            total_free_size += size_item;
            region_fl_item = next_fl_item;
        }
        assert (total_free_size == region->free_list_size);
    }
}
#endif //USE_REGIONS

#ifdef FEATURE_EVENT_TRACE
uint16_t allocator::count_largest_items (etw_bucket_info* bucket_info,
                                         size_t max_size,
                                         size_t max_item_count,
                                         size_t* recorded_fl_info_size)
{
    assert (gen_number == max_generation);

    size_t size_counted_total = 0;
    size_t items_counted_total = 0;
    uint16_t bucket_info_index = 0;
    for (int i = (num_buckets - 1); i >= 0; i--)
    {
        uint32_t items_counted = 0;
        size_t size_counted = 0;
        uint8_t* free_item = alloc_list_head_of ((unsigned int)i);
        while (free_item)
        {
            assert (((CObjectHeader*)free_item)->IsFree());

            size_t free_item_size = Align (size (free_item));
            size_counted_total += free_item_size;
            size_counted += free_item_size;
            items_counted_total++;
            items_counted++;

            if ((size_counted_total > max_size) || (items_counted > max_item_count))
            {
                bucket_info[bucket_info_index++].set ((uint16_t)i, items_counted, size_counted);
                *recorded_fl_info_size = size_counted_total;
                return bucket_info_index;
            }

            free_item = free_list_slot (free_item);
        }

        if (items_counted)
        {
            bucket_info[bucket_info_index++].set ((uint16_t)i, items_counted, size_counted);
        }
    }

    *recorded_fl_info_size = size_counted_total;
    return bucket_info_index;
}
#endif //FEATURE_EVENT_TRACE

#ifdef FEATURE_STRUCTALIGN
inline
uint8_t* StructAlign (uint8_t* origPtr, int requiredAlignment, ptrdiff_t alignmentOffset=OBJECT_ALIGNMENT_OFFSET)
{
    // required alignment must be a power of two
    _ASSERTE(((size_t)origPtr & ALIGNCONST) == 0);
    _ASSERTE(((requiredAlignment - 1) & requiredAlignment) == 0);
    _ASSERTE(requiredAlignment >= sizeof(void *));
    _ASSERTE(requiredAlignment <= MAX_STRUCTALIGN);

    // When this method is invoked for individual objects (i.e., alignmentOffset
    // is just the size of the PostHeader), what needs to be aligned when
    // we're done is the pointer to the payload of the object (which means
    // the actual resulting object pointer is typically not aligned).

    uint8_t* result = (uint8_t*)Align ((size_t)origPtr + alignmentOffset, requiredAlignment-1) - alignmentOffset;
    ptrdiff_t alignpad = result - origPtr;

    return result + AdjustmentForMinPadSize (alignpad, requiredAlignment);
}

uint8_t* gc_heap::pad_for_alignment (uint8_t* newAlloc, int requiredAlignment, size_t size, alloc_context* acontext)
{
    uint8_t* alignedPtr = StructAlign (newAlloc, requiredAlignment);
    if (alignedPtr != newAlloc) {
        make_unused_array (newAlloc, alignedPtr - newAlloc);
    }
    acontext->alloc_ptr = alignedPtr + Align (size);
    return alignedPtr;
}

uint8_t* gc_heap::pad_for_alignment_large (uint8_t* newAlloc, int requiredAlignment, size_t size)
{
    uint8_t* alignedPtr = StructAlign (newAlloc, requiredAlignment);
    if (alignedPtr != newAlloc) {
        make_unused_array (newAlloc, alignedPtr - newAlloc);
    }
    if (alignedPtr < newAlloc + ComputeMaxStructAlignPadLarge (requiredAlignment)) {
        make_unused_array (alignedPtr + AlignQword (size), newAlloc + ComputeMaxStructAlignPadLarge (requiredAlignment) - alignedPtr);
    }
    return alignedPtr;
}

#endif //FEATURE_STRUCTALIGN
#ifdef DOUBLY_LINKED_FL
// This is used when we need to clear the prev bit for a free object we made because we know
// it's not actually a free obj (it's just a temporary thing during allocation).
void clear_prev_bit (uint8_t* o, size_t size)
{
    if (size >= min_free_list)
    {
        free_list_prev (o) = 0;
    }
}

#endif //DOUBLY_LINKED_FL

heap_segment*
gc_heap::get_uoh_segment (int gen_number, size_t size, BOOL* did_full_compact_gc, enter_msl_status* msl_status)
{
    *did_full_compact_gc = FALSE;
    size_t last_full_compact_gc_count = get_full_compact_gc_count();

    //access to get_segment needs to be serialized
    add_saved_spinlock_info (true, me_release, mt_get_large_seg, msl_entered);
    leave_spin_lock (&more_space_lock_uoh);
    enter_spin_lock (&gc_heap::gc_lock);
    dprintf (SPINLOCK_LOG, ("[%d]Seg: Egc", heap_number));
    // if a GC happened between here and before we ask for a segment in
    // get_uoh_segment, we need to count that GC.
    size_t current_full_compact_gc_count = get_full_compact_gc_count();

    if (current_full_compact_gc_count > last_full_compact_gc_count)
    {
        *did_full_compact_gc = TRUE;
    }

    if (should_move_heap (&more_space_lock_uoh))
    {
        *msl_status = msl_retry_different_heap;
        leave_spin_lock (&gc_heap::gc_lock);
        return NULL;
    }

    heap_segment* res = get_segment_for_uoh (gen_number, size
#ifdef MULTIPLE_HEAPS
                                            , this
#endif //MULTIPLE_HEAPS
                                            );

    dprintf (SPINLOCK_LOG, ("[%d]Seg: A Lgc", heap_number));
    leave_spin_lock (&gc_heap::gc_lock);
    *msl_status = enter_spin_lock_msl (&more_space_lock_uoh);
    if (*msl_status == msl_retry_different_heap)
        return NULL;

    add_saved_spinlock_info (true, me_acquire, mt_get_large_seg, *msl_status);

    return res;
}

#ifdef MULTIPLE_HEAPS
#ifdef HEAP_BALANCE_INSTRUMENTATION
// We could consider optimizing it so we don't need to get the tid
// everytime but it's not very expensive to get.
void add_to_hb_numa (
    int proc_no,
    int ideal_proc_no,
    int alloc_heap,
    bool multiple_procs_p,
    bool alloc_count_p,
    bool set_ideal_p)
{
    int tid = (int)GCToOSInterface::GetCurrentThreadIdForLogging ();
    int64_t timestamp = minipal_hires_ticks ();

    int saved_proc_no = proc_no;
    int numa_no = -1;
    proc_no = get_proc_index_numa (proc_no, &numa_no);

    heap_balance_info_numa* hb_info_numa_node = &hb_info_numa_nodes[numa_no];

    heap_balance_info_proc* hb_info_proc = &(hb_info_numa_node->hb_info_procs[proc_no]);
    int index = hb_info_proc->index;
    int count = hb_info_proc->count;

    if (index == count)
    {
        // Too much info inbetween GCs. This can happen if the thread is scheduled on a different
        // processor very often so it caused us to log many entries due to that reason. You could
        // increase default_max_hb_heap_balance_info but this usually indicates a problem that
        // should be investigated.
        dprintf (HEAP_BALANCE_LOG, ("too much info between GCs, already logged %d entries", index));
        GCToOSInterface::DebugBreak ();
    }
    heap_balance_info* hb_info = &(hb_info_proc->hb_info[index]);

    dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMP[p%3d->%3d(i:%3d), N%d] #%4d: %zd, tid %d, ah: %d, m: %d, p: %d, i: %d",
        saved_proc_no, proc_no, ideal_proc_no, numa_no, index,
        (timestamp - start_raw_ts) / 1000, tid, alloc_heap, (int)multiple_procs_p, (int)(!alloc_count_p), (int)set_ideal_p));

    if (multiple_procs_p)
    {
        tid |= (1 << (sizeof (tid) * 8 - 1));
    }

    if (!alloc_count_p)
    {
        alloc_heap |= (1 << (sizeof (alloc_heap) * 8 - 1));
    }

    if (set_ideal_p)
    {
        alloc_heap |= (1 << (sizeof (alloc_heap) * 8 - 2));
    }

    hb_info->timestamp = timestamp;
    hb_info->tid = tid;
    hb_info->alloc_heap = alloc_heap;
    hb_info->ideal_proc_no = ideal_proc_no;
    (hb_info_proc->index)++;
}

#endif //HEAP_BALANCE_INSTRUMENTATION
#endif //MULTIPLE_HEAPS

//for_gc_p indicates that the work is being done for GC,
//as opposed to concurrent heap verification
void gc_heap::fix_youngest_allocation_area()
{
    // The gen 0 alloc context is never used for allocation in the allocator path. It's
    // still used in the allocation path during GCs.
    assert (generation_allocation_pointer (youngest_generation) == nullptr);
    assert (generation_allocation_limit (youngest_generation) == nullptr);
    heap_segment_allocated (ephemeral_heap_segment) = alloc_allocated;
    assert (heap_segment_mem (ephemeral_heap_segment) <= heap_segment_allocated (ephemeral_heap_segment));
    assert (heap_segment_allocated (ephemeral_heap_segment) <= heap_segment_reserved (ephemeral_heap_segment));
}

//for_gc_p indicates that the work is being done for GC,
//as opposed to concurrent heap verification
void gc_heap::fix_allocation_context (alloc_context* acontext, BOOL for_gc_p,
                                      BOOL record_ac_p)
{
    dprintf (3, ("Fixing allocation context %zx: ptr: %zx, limit: %zx",
                 (size_t)acontext,
                 (size_t)acontext->alloc_ptr, (size_t)acontext->alloc_limit));

    if (acontext->alloc_ptr == 0)
    {
        return;
    }
    int align_const = get_alignment_constant (TRUE);
#ifdef USE_REGIONS
    bool is_ephemeral_heap_segment = in_range_for_segment (acontext->alloc_limit, ephemeral_heap_segment);
#else // USE_REGIONS
    bool is_ephemeral_heap_segment = true;
#endif // USE_REGIONS
    if ((!is_ephemeral_heap_segment) || ((size_t)(alloc_allocated - acontext->alloc_limit) > Align (min_obj_size, align_const)) ||
        !for_gc_p)
    {
        uint8_t*  point = acontext->alloc_ptr;
        size_t  size = (acontext->alloc_limit - acontext->alloc_ptr);
        // the allocation area was from the free list
        // it was shortened by Align (min_obj_size) to make room for
        // at least the shortest unused object
        size += Align (min_obj_size, align_const);
        assert ((size >= Align (min_obj_size)));

        dprintf(3,("Making unused area [%zx, %zx[", (size_t)point,
                    (size_t)point + size ));
        make_unused_array (point, size);

        if (for_gc_p)
        {
            generation_free_obj_space (generation_of (0)) += size;
            if (record_ac_p)
                alloc_contexts_used ++;
        }
    }
    else if (for_gc_p)
    {
        assert (is_ephemeral_heap_segment);
        alloc_allocated = acontext->alloc_ptr;
        assert (heap_segment_allocated (ephemeral_heap_segment) <=
                heap_segment_committed (ephemeral_heap_segment));
        if (record_ac_p)
            alloc_contexts_used ++;
    }

    if (for_gc_p)
    {
        retire_allocation_context (acontext);
    }
}

void gc_heap::retire_allocation_context (alloc_context* acontext)
{
    size_t unused_bytes = acontext->alloc_limit - acontext->alloc_ptr;
    acontext->alloc_bytes -= unused_bytes;
    total_alloc_bytes_soh -= unused_bytes;

    acontext->alloc_ptr = 0;
    acontext->alloc_limit = acontext->alloc_ptr;
}

//used by the heap verification for concurrent gc.
//it nulls out the words set by fix_allocation_context for heap_verification
void repair_allocation (gc_alloc_context* acontext, void*)
{
    uint8_t*  point = acontext->alloc_ptr;

    if (point != 0)
    {
        dprintf (3, ("Clearing [%zx, %zx[", (size_t)acontext->alloc_ptr,
                     (size_t)acontext->alloc_limit+Align(min_obj_size)));
        memclr (acontext->alloc_ptr - plug_skew,
                (acontext->alloc_limit - acontext->alloc_ptr)+Align (min_obj_size));
    }
}

void gc_heap::retire_allocation (gc_alloc_context* gc_context, void*)
{
    alloc_context* acontext = static_cast<alloc_context*>(gc_context);
    uint8_t* point = acontext->alloc_ptr;

    if (point != 0)
    {
        dprintf (3, ("Retire [%zx, %zx[", (size_t)acontext->alloc_ptr,
                     (size_t)acontext->alloc_limit+Align(min_obj_size)));
        gc_heap* hp = heap_of (point);
        hp->retire_allocation_context (acontext);
    }
}

void gc_heap::repair_allocation_contexts (BOOL repair_p)
{
    GCToEEInterface::GcEnumAllocContexts (repair_p ? repair_allocation : retire_allocation, NULL);
}

struct fix_alloc_context_args
{
    BOOL for_gc_p;
    void* heap;
};
void fix_alloc_context (gc_alloc_context* acontext, void* param)
{
    fix_alloc_context_args* args = (fix_alloc_context_args*)param;
#if defined(ARENA_SCOPES) && !defined(MULTIPLE_HEAPS)
    // In workstation GC a non-GC fix (for_gc_p FALSE, heap NULL) would reach
    // GCHeap::FixAllocContext as (ctx, NULL, NULL), which is how the EE tears
    // down a dying thread's context. Fix the context here instead.
    alloc_context* ac = static_cast<alloc_context*>(acontext);
    if (!gc_heap::arena_fix_thread_context (ac, args->for_gc_p))
    {
        gc_heap::fix_allocation_context (ac, args->for_gc_p, TRUE);
    }
#else
    g_theGCHeap->FixAllocContext(acontext, (void*)(size_t)(args->for_gc_p), args->heap);
#endif //ARENA_SCOPES && !MULTIPLE_HEAPS
}

void gc_heap::fix_allocation_contexts (BOOL for_gc_p)
{
    fix_alloc_context_args args;
    args.for_gc_p = for_gc_p;
    args.heap = __this;

    GCToEEInterface::GcEnumAllocContexts(fix_alloc_context, &args);
    fix_youngest_allocation_area();
}

void gc_heap::fix_older_allocation_area (generation* older_gen)
{
    heap_segment* older_gen_seg = generation_allocation_segment (older_gen);
    if (generation_allocation_limit (older_gen) !=
        heap_segment_plan_allocated (older_gen_seg))
    {
        uint8_t*  point = generation_allocation_pointer (older_gen);

        size_t  size = (generation_allocation_limit (older_gen) - generation_allocation_pointer (older_gen));
        if (size != 0)
        {
            assert ((size >= Align (min_obj_size)));
            dprintf(3,("Making unused area [%zx, %zx[", (size_t)point, (size_t)point+size));
            make_unused_array (point, size);
            if (size >= min_free_list)
            {
                generation_allocator (older_gen)->thread_item_front (point, size);
                add_gen_free (older_gen->gen_num, size);
                generation_free_list_space (older_gen) += size;
            }
            else
            {
                generation_free_obj_space (older_gen) += size;
            }
        }
    }
    else
    {
        assert (older_gen_seg != ephemeral_heap_segment);
        heap_segment_plan_allocated (older_gen_seg) =
            generation_allocation_pointer (older_gen);
        generation_allocation_limit (older_gen) =
            generation_allocation_pointer (older_gen);
    }

    generation_allocation_pointer (older_gen) = 0;
    generation_allocation_limit (older_gen) = 0;
}

#ifdef MULTIPLE_HEAPS
// make sure this allocation context does not point to idle heaps
void gc_heap::fix_allocation_context_heaps (gc_alloc_context* gc_context, void*)
{
    alloc_context* acontext = (alloc_context*)gc_context;
    GCHeap* pHomeHeap = acontext->get_home_heap ();
    int home_hp_num = pHomeHeap ? pHomeHeap->pGenGCHeap->heap_number : 0;
    if (home_hp_num >= gc_heap::n_heaps)
    {
        home_hp_num %= gc_heap::n_heaps;
        acontext->set_home_heap (GCHeap::GetHeap (home_hp_num));
    }
    GCHeap* pAllocHeap = acontext->get_alloc_heap ();
    int alloc_hp_num = pAllocHeap ? pAllocHeap->pGenGCHeap->heap_number : 0;
    if (alloc_hp_num >= gc_heap::n_heaps)
    {
        alloc_hp_num %= gc_heap::n_heaps;
        acontext->set_alloc_heap (GCHeap::GetHeap (alloc_hp_num));
        gc_heap* hp = acontext->get_alloc_heap ()->pGenGCHeap;
        hp->alloc_context_count = hp->alloc_context_count + 1;
    }
}

// make sure no allocation contexts point to idle heaps
void gc_heap::fix_allocation_contexts_heaps()
{
    GCToEEInterface::GcEnumAllocContexts (fix_allocation_context_heaps, nullptr);
}

#endif //MULTIPLE_HEAPS

void gc_heap::set_allocation_heap_segment (generation* gen)
{
#ifdef USE_REGIONS
    heap_segment* seg = heap_segment_rw (generation_start_segment (gen));
    dprintf (REGIONS_LOG, ("set gen%d alloc seg to start seg %p", gen->gen_num, heap_segment_mem (seg)));
#else
    uint8_t* p = generation_allocation_start (gen);
    assert (p);
    heap_segment* seg = generation_allocation_segment (gen);
    if (in_range_for_segment (p, seg))
        return;

    // try ephemeral heap segment in case of heap expansion
    seg = ephemeral_heap_segment;
    if (!in_range_for_segment (p, seg))
    {
        seg = heap_segment_rw (generation_start_segment (gen));

        _ASSERTE(seg != NULL);

        while (!in_range_for_segment (p, seg))
        {
            seg = heap_segment_next_rw (seg);
            _ASSERTE(seg != NULL);
        }
    }
#endif //USE_REGIONS

    generation_allocation_segment (gen) = seg;
}

void gc_heap::reset_allocation_pointers (generation* gen, uint8_t* start)
{
    assert (start);
    assert (Align ((size_t)start) == (size_t)start);
#ifndef USE_REGIONS
    generation_allocation_start (gen) = start;
#endif //!USE_REGIONS
    generation_allocation_pointer (gen) =  0;//start + Align (min_obj_size);
    generation_allocation_limit (gen) = 0;//generation_allocation_pointer (gen);
    set_allocation_heap_segment (gen);
}

bool gc_heap::new_allocation_allowed (int gen_number)
{
    if (dd_new_allocation (dynamic_data_of (gen_number)) < 0)
    {
        return FALSE;
    }
#ifndef MULTIPLE_HEAPS
    else if ((settings.pause_mode != pause_no_gc) && (gen_number == 0))
    {
        dynamic_data* dd0 = dynamic_data_of (0);
        dprintf (3, ("evaluating, running amount %zd - new %zd = %zd",
            allocation_running_amount, dd_new_allocation (dd0),
            (allocation_running_amount - dd_new_allocation (dd0))));
        if ((allocation_running_amount - dd_new_allocation (dd0)) >
            dd_min_size (dd0))
        {
            int64_t ctime = minipal_lowres_ticks();
            if ((ctime - allocation_running_time) > 1000)
            {
                dprintf (2, (">1s since last gen0 gc"));
                return FALSE;
            }
            else
            {
                allocation_running_amount = dd_new_allocation (dd0);
            }
        }
    }
#endif //MULTIPLE_HEAPS
    return TRUE;
}

#ifdef SHORT_PLUGS
inline
void set_padding_in_expand (uint8_t* old_loc,
                            BOOL set_padding_on_saved_p,
                            mark* pinned_plug_entry)
{
    if (set_padding_on_saved_p)
    {
        set_plug_padded (get_plug_start_in_saved (old_loc, pinned_plug_entry));
    }
    else
    {
        set_plug_padded (old_loc);
    }
}

#endif //SHORT_PLUGS

inline
BOOL gc_heap::size_fit_p (size_t size REQD_ALIGN_AND_OFFSET_DCL, uint8_t* alloc_pointer, uint8_t* alloc_limit,
                          uint8_t* old_loc, int use_padding)
{
    BOOL already_padded = FALSE;
#ifdef SHORT_PLUGS
    if ((old_loc != 0) && (use_padding & USE_PADDING_FRONT))
    {
        alloc_pointer = alloc_pointer + Align (min_obj_size);
        already_padded = TRUE;
    }
#endif //SHORT_PLUGS

    if (!((old_loc == 0) || same_large_alignment_p (old_loc, alloc_pointer)))
        size = size + switch_alignment_size (already_padded);

#ifdef FEATURE_STRUCTALIGN
    alloc_pointer = StructAlign(alloc_pointer, requiredAlignment, alignmentOffset);
#endif // FEATURE_STRUCTALIGN

    // in allocate_in_condemned_generation we can have this when we
    // set the alloc_limit to plan_allocated which could be less than
    // alloc_ptr
    if (alloc_limit < alloc_pointer)
    {
        return FALSE;
    }

    if (old_loc != 0)
    {
        return (((size_t)(alloc_limit - alloc_pointer) >= (size + ((use_padding & USE_PADDING_TAIL)? Align(min_obj_size) : 0)))
#ifdef SHORT_PLUGS
                ||((!(use_padding & USE_PADDING_FRONT)) && ((alloc_pointer + size) == alloc_limit))
#else //SHORT_PLUGS
                ||((alloc_pointer + size) == alloc_limit)
#endif //SHORT_PLUGS
            );
    }
    else
    {
        assert (size == Align (min_obj_size));
        return ((size_t)(alloc_limit - alloc_pointer) >= size);
    }
}

inline
BOOL gc_heap::a_size_fit_p (size_t size, uint8_t* alloc_pointer, uint8_t* alloc_limit,
                            int align_const)
{
    // We could have run into cases where this is true when alloc_allocated is the
    // the same as the seg committed.
    if (alloc_limit < alloc_pointer)
    {
        return FALSE;
    }

    return ((size_t)(alloc_limit - alloc_pointer) >= (size + Align(min_obj_size, align_const)));
}

// Grow by committing more pages
BOOL gc_heap::grow_heap_segment (heap_segment* seg, uint8_t* high_address, bool* hard_limit_exceeded_p, size_t min_commit)
{
    assert (high_address <= heap_segment_reserved (seg));

    if (hard_limit_exceeded_p)
        *hard_limit_exceeded_p = false;

    //return 0 if we are at the end of the segment.
    if (align_on_page (high_address) > heap_segment_reserved (seg))
        return FALSE;

    if (high_address <= heap_segment_committed (seg))
        return TRUE;

    size_t c_size = align_on_page ((size_t)(high_address - heap_segment_committed (seg)));
    c_size = max (c_size, ((min_commit != 0) ? min_commit : (size_t)commit_min_th));
    c_size = min (c_size, (size_t)(heap_segment_reserved (seg) - heap_segment_committed (seg)));

    if (c_size == 0)
        return FALSE;

    STRESS_LOG2(LF_GC, LL_INFO10000,
                "Growing heap_segment: %zx high address: %zx\n",
                (size_t)seg, (size_t)high_address);

    bool ret = virtual_commit (heap_segment_committed (seg), c_size, heap_segment_oh (seg), heap_number, hard_limit_exceeded_p);
    if (ret)
    {
        heap_segment_committed (seg) += c_size;

        STRESS_LOG1(LF_GC, LL_INFO10000, "New commit: %zx\n",
                    (size_t)heap_segment_committed (seg));

        assert (heap_segment_committed (seg) <= heap_segment_reserved (seg));
        assert (high_address <= heap_segment_committed (seg));

#if defined(MULTIPLE_HEAPS) && !defined(USE_REGIONS)
        // we should never increase committed beyond decommit target when gradual
        // decommit is in progress - if we do, this means commit and decommit are
        // going on at the same time.
        assert (!gradual_decommit_in_progress_p ||
                (seg != ephemeral_heap_segment) ||
                (heap_segment_committed (seg) <= heap_segment_decommit_target (seg)));
#endif //MULTIPLE_HEAPS && !USE_REGIONS
    }

    return !!ret;
}

inline
int gc_heap::grow_heap_segment (heap_segment* seg, uint8_t* allocated, uint8_t* old_loc, size_t size,
                                BOOL pad_front_p  REQD_ALIGN_AND_OFFSET_DCL)
{
    BOOL already_padded = FALSE;
#ifdef SHORT_PLUGS
    if ((old_loc != 0) && pad_front_p)
    {
        allocated = allocated + Align (min_obj_size);
        already_padded = TRUE;
    }
#endif //SHORT_PLUGS

    if (!((old_loc == 0) || same_large_alignment_p (old_loc, allocated)))
        size += switch_alignment_size (already_padded);

#ifdef FEATURE_STRUCTALIGN
    size_t pad = ComputeStructAlignPad(allocated, requiredAlignment, alignmentOffset);
    return grow_heap_segment (seg, allocated + pad + size);
#else // FEATURE_STRUCTALIGN
    return grow_heap_segment (seg, allocated + size);
#endif // FEATURE_STRUCTALIGN
}

// thread this object to the front of gen's free list and update stats.
void gc_heap::thread_free_item_front (generation* gen, uint8_t* free_start, size_t free_size)
{
    make_unused_array (free_start, free_size);
    generation_free_list_space (gen) += free_size;
    generation_allocator(gen)->thread_item_front (free_start, free_size);
    add_gen_free (gen->gen_num, free_size);

    if (gen->gen_num == max_generation)
    {
        dprintf (2, ("AO h%d: gen2F+: %p(%zd)->%zd, FO: %zd",
            heap_number, free_start, free_size,
            generation_free_list_space (gen), generation_free_obj_space (gen)));
    }
}

#ifdef DOUBLY_LINKED_FL
void gc_heap::thread_item_front_added (generation* gen, uint8_t* free_start, size_t free_size)
{
    make_unused_array (free_start, free_size);
    generation_free_list_space (gen) += free_size;
    int bucket_index = generation_allocator(gen)->thread_item_front_added (free_start, free_size);

    if (gen->gen_num == max_generation)
    {
        dprintf (2, ("AO [h%d] gen2FL+: %p(%zd)->%zd",
            heap_number, free_start, free_size, generation_free_list_space (gen)));
    }

    add_gen_free (gen->gen_num, free_size);
}

#endif //DOUBLY_LINKED_FL

// this is for free objects that are not on the free list; also update stats.
void gc_heap::make_free_obj (generation* gen, uint8_t* free_start, size_t free_size)
{
    make_unused_array (free_start, free_size);
    generation_free_obj_space (gen) += free_size;

    if (gen->gen_num == max_generation)
    {
        dprintf (2, ("AO [h%d] gen2FO+: %p(%zd)->%zd",
            heap_number, free_start, free_size, generation_free_obj_space (gen)));
    }
}

//used only in older generation allocation (i.e during gc).
void gc_heap::adjust_limit (uint8_t* start, size_t limit_size, generation* gen)
{
    dprintf (3, ("gc Expanding segment allocation"));
    heap_segment* seg = generation_allocation_segment (gen);
    if ((generation_allocation_limit (gen) != start) || (start != heap_segment_plan_allocated (seg)))
    {
        if (generation_allocation_limit (gen) == heap_segment_plan_allocated (seg))
        {
            assert (generation_allocation_pointer (gen) >= heap_segment_mem (seg));
            assert (generation_allocation_pointer (gen) <= heap_segment_committed (seg));
            heap_segment_plan_allocated (generation_allocation_segment (gen)) = generation_allocation_pointer (gen);
        }
        else
        {
            uint8_t*  hole = generation_allocation_pointer (gen);
            size_t  size = (generation_allocation_limit (gen) - generation_allocation_pointer (gen));

            if (size != 0)
            {
                dprintf (3, ("filling up hole: %p, size %zx", hole, size));
                size_t allocated_size = generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen);
#ifdef DOUBLY_LINKED_FL
                if (gen->gen_num == max_generation)
                {
                    // For BGC since we need to thread the max_gen's free list as a doubly linked list we need to
                    // preserve 5 ptr-sized words: SB | MT | Len | Next | Prev
                    // This means we cannot simply make a filler free object right after what's allocated in this
                    // alloc context if that's < 5-ptr sized.
                    //
                    if (allocated_size <= min_free_item_no_prev)
                    {
                        // We can't make the free object just yet. Need to record the size.
                        size_t* filler_free_obj_size_location = (size_t*)(generation_allocation_context_start_region (gen) +
                                                                          min_free_item_no_prev);
                        size_t filler_free_obj_size = 0;
                        if (size >= (Align (min_free_list) + Align (min_obj_size)))
                        {

                            filler_free_obj_size = Align (min_obj_size);
                            size_t fl_size = size - filler_free_obj_size;
                            thread_item_front_added (gen, (hole + filler_free_obj_size), fl_size);
                        }
                        else
                        {
                            filler_free_obj_size = size;
                        }

                        generation_free_obj_space (gen) += filler_free_obj_size;
                        *filler_free_obj_size_location = filler_free_obj_size;
                        uint8_t* old_loc = generation_last_free_list_allocated (gen);

                        // check if old_loc happens to be in a saved plug_and_gap with a pinned plug after it
                        uint8_t* saved_plug_and_gap = nullptr;
                        if (saved_pinned_plug_index != INVALID_SAVED_PINNED_PLUG_INDEX)
                        {
                            saved_plug_and_gap = pinned_plug (pinned_plug_of (saved_pinned_plug_index)) - sizeof(plug_and_gap);

                            dprintf (3333, ("[h%d] sppi: %zd mtos: %zd old_loc: %p pp: %p(%zd) offs: %zd",
                                heap_number,
                                saved_pinned_plug_index,
                                mark_stack_tos,
                                old_loc,
                                pinned_plug (pinned_plug_of (saved_pinned_plug_index)),
                                pinned_len (pinned_plug_of (saved_pinned_plug_index)),
                                old_loc - saved_plug_and_gap));
                        }
                        size_t offset = old_loc - saved_plug_and_gap;
                        if (offset < sizeof(gap_reloc_pair))
                        {
                            // the object at old_loc must be at least min_obj_size
                            assert (offset <= sizeof(plug_and_gap) - min_obj_size);

                            // if so, set the bit in the saved info instead
                            set_free_obj_in_compact_bit ((uint8_t*)(&pinned_plug_of (saved_pinned_plug_index)->saved_pre_plug_reloc) + offset);
                        }
                        else
                        {
#ifdef _DEBUG
                            // check this looks like an object
                            header(old_loc)->Validate();
#endif //_DEBUG
                            set_free_obj_in_compact_bit (old_loc);
                        }

                        dprintf (3333, ("[h%d] ac: %p->%p((%zd < %zd), Pset %p s->%zd", heap_number,
                            generation_allocation_context_start_region (gen), generation_allocation_pointer (gen),
                            allocated_size, min_free_item_no_prev, filler_free_obj_size_location, filler_free_obj_size));
                    }
                    else
                    {
                        if (size >= Align (min_free_list))
                        {
                            thread_item_front_added (gen, hole, size);
                        }
                        else
                        {
                            make_free_obj (gen, hole, size);
                        }
                    }
                }
                else
#endif //DOUBLY_LINKED_FL
                {
                    // TODO: this should be written the same way as the above, ie, it should check
                    // allocated_size first, but it doesn't need to do MAKE_FREE_OBJ_IN_COMPACT
                    // related things.
                    if (size >= Align (min_free_list))
                    {
                        if (allocated_size < min_free_item_no_prev)
                        {
                            if (size >= (Align (min_free_list) + Align (min_obj_size)))
                            {
                                //split hole into min obj + threadable free item
                                make_free_obj (gen, hole, min_obj_size);
                                thread_free_item_front (gen, (hole + Align (min_obj_size)),
                                    (size - Align (min_obj_size)));
                            }
                            else
                            {
                                dprintf (3, ("allocated size too small, can't put back rest on free list %zx",
                                    allocated_size));
                                make_free_obj (gen, hole, size);
                            }
                        }
                        else
                        {
                            dprintf (3, ("threading hole in front of free list"));
                            thread_free_item_front (gen, hole, size);
                        }
                    }
                    else
                    {
                        make_free_obj (gen, hole, size);
                    }
                }
            }
        }
        generation_allocation_pointer (gen) = start;
        generation_allocation_context_start_region (gen) = start;
    }
    generation_allocation_limit (gen) = (start + limit_size);
}

void verify_mem_cleared (uint8_t* start, size_t size)
{
    if (!Aligned (size))
    {
        FATAL_GC_ERROR();
    }

    PTR_PTR curr_ptr = (PTR_PTR) start;
    for (size_t i = 0; i < size / sizeof(PTR_PTR); i++)
    {
        if (*(curr_ptr++) != 0)
        {
            FATAL_GC_ERROR();
        }
    }
}

#if defined (VERIFY_HEAP) && defined (BACKGROUND_GC)
// makes sure that the mark array bits between start and end are 0.
void gc_heap::check_batch_mark_array_bits (uint8_t* start, uint8_t* end)
{
    size_t start_mark_bit = mark_bit_of (start);
    size_t end_mark_bit = mark_bit_of (end);
    unsigned int startbit = mark_bit_bit (start_mark_bit);
    unsigned int endbit = mark_bit_bit (end_mark_bit);
    size_t startwrd = mark_bit_word (start_mark_bit);
    size_t endwrd = mark_bit_word (end_mark_bit);

    //dprintf (3, ("Setting all mark array bits between [%zx:%zx-[%zx:%zx",
    //    (size_t)start, (size_t)start_mark_bit,
    //    (size_t)end, (size_t)end_mark_bit));

    unsigned int firstwrd = ~(lowbits (~0, startbit));
    unsigned int lastwrd = ~(highbits (~0, endbit));

    if (startwrd == endwrd)
    {
        unsigned int wrd = firstwrd & lastwrd;
        if (mark_array[startwrd] & wrd)
        {
            dprintf  (1, ("The %x portion of mark bits at 0x%zx:0x%x(addr: 0x%p) were not cleared",
                            wrd, startwrd,
                            mark_array [startwrd], mark_word_address (startwrd)));
            FATAL_GC_ERROR();
        }
        return;
    }

    // set the first mark word.
    if (startbit)
    {
        if (mark_array[startwrd] & firstwrd)
        {
            dprintf  (1, ("The %x portion of mark bits at 0x%zx:0x%x(addr: 0x%p) were not cleared",
                            firstwrd, startwrd,
                            mark_array [startwrd], mark_word_address (startwrd)));
            FATAL_GC_ERROR();
        }

        startwrd++;
    }

    for (size_t wrdtmp = startwrd; wrdtmp < endwrd; wrdtmp++)
    {
        if (mark_array[wrdtmp])
        {
            dprintf  (1, ("The mark bits at 0x%zx:0x%x(addr: 0x%p) were not cleared",
                            wrdtmp,
                            mark_array [wrdtmp], mark_word_address (wrdtmp)));
            FATAL_GC_ERROR();
        }
    }

    // set the last mark word.
    if (endbit)
    {
        if (mark_array[endwrd] & lastwrd)
        {
            dprintf  (1, ("The %x portion of mark bits at 0x%x:0x%x(addr: 0x%p) were not cleared",
                            lastwrd, lastwrd,
                            mark_array [lastwrd], mark_word_address (lastwrd)));
            FATAL_GC_ERROR();
        }
    }
}

#endif

void gc_heap::adjust_limit_clr (uint8_t* start, size_t limit_size, size_t size,
                                alloc_context* acontext, uint32_t flags,
                                heap_segment* seg, int align_const, int gen_number)
{
    bool uoh_p = (gen_number > 0);
    GCSpinLock* msl = uoh_p ? &more_space_lock_uoh : &more_space_lock_soh;
    uint64_t& total_alloc_bytes = uoh_p ? total_alloc_bytes_uoh : total_alloc_bytes_soh;

    size_t aligned_min_obj_size = Align(min_obj_size, align_const);

#ifdef USE_REGIONS
    if (seg)
    {
        assert (heap_segment_used (seg) <= heap_segment_committed (seg));
    }
#endif //USE_REGIONS

#ifdef MULTIPLE_HEAPS
    if (gen_number == 0)
    {
        if (!gen0_allocated_after_gc_p)
        {
            gen0_allocated_after_gc_p = true;
        }
    }
#endif //MULTIPLE_HEAPS

    dprintf (3, ("Expanding segment allocation [%zx, %zx[", (size_t)start,
               (size_t)start + limit_size - aligned_min_obj_size));

    if ((acontext->alloc_limit != start) &&
        (acontext->alloc_limit + aligned_min_obj_size)!= start)
    {
        uint8_t*  hole = acontext->alloc_ptr;
        if (hole != 0)
        {
            size_t  ac_size = (acontext->alloc_limit - acontext->alloc_ptr);
            dprintf (3, ("filling up hole [%zx, %zx[", (size_t)hole, (size_t)hole + ac_size + aligned_min_obj_size));
            // when we are finishing an allocation from a free list
            // we know that the free area was Align(min_obj_size) larger
            acontext->alloc_bytes -= ac_size;
            total_alloc_bytes -= ac_size;
            size_t free_obj_size = ac_size + aligned_min_obj_size;
            make_unused_array (hole, free_obj_size);
            generation_free_obj_space (generation_of (gen_number)) += free_obj_size;
        }
        acontext->alloc_ptr = start;
    }
    else
    {
        if (gen_number == 0)
        {
#ifdef USE_REGIONS
            if (acontext->alloc_ptr == 0)
            {
                acontext->alloc_ptr = start;
            }
            else
#endif //USE_REGIONS
            {
                size_t pad_size = aligned_min_obj_size;
                dprintf (3, ("contiguous ac: making min obj gap %p->%p(%zd)",
                    acontext->alloc_ptr, (acontext->alloc_ptr + pad_size), pad_size));
                make_unused_array (acontext->alloc_ptr, pad_size);
                acontext->alloc_ptr += pad_size;
            }
        }
    }
    acontext->alloc_limit = (start + limit_size - aligned_min_obj_size);
    size_t added_bytes = limit_size - ((gen_number <= max_generation) ? aligned_min_obj_size : 0);
    acontext->alloc_bytes += added_bytes;
    total_alloc_bytes     += added_bytes;

    size_t etw_allocation_amount = 0;
    bool fire_event_p = update_alloc_info (gen_number, added_bytes, &etw_allocation_amount);

    uint8_t* saved_used = 0;

    if (seg)
    {
        saved_used = heap_segment_used (seg);
    }

    if (seg == ephemeral_heap_segment)
    {
        //Sometimes the allocated size is advanced without clearing the
        //memory. Let's catch up here
        if (heap_segment_used (seg) < (alloc_allocated - plug_skew))
        {
            heap_segment_used (seg) = alloc_allocated - plug_skew;
            assert (heap_segment_mem (seg) <= heap_segment_used (seg));
            assert (heap_segment_used (seg) <= heap_segment_reserved (seg));
        }
    }
#ifdef BACKGROUND_GC
    else if (seg)
    {
        uint8_t* old_allocated = heap_segment_allocated (seg) - plug_skew - limit_size;
#ifdef FEATURE_LOH_COMPACTION
        if (gen_number == loh_generation)
        {
            old_allocated -= Align (loh_padding_obj_size, align_const);
        }
#endif //FEATURE_LOH_COMPACTION

        assert (heap_segment_used (seg) >= old_allocated);
    }
#endif //BACKGROUND_GC

    // we are going to clear a right-edge exclusive span [clear_start, clear_limit)
    // but will adjust for cases when object is ok to stay dirty or the space has not seen any use yet
    // NB: the size and limit_size include syncblock, which is to the -1 of the object start
    //     that effectively shifts the allocation by `plug_skew`
    uint8_t* clear_start = start - plug_skew;
    uint8_t* clear_limit = start + limit_size - plug_skew;

    if (flags & GC_ALLOC_ZEROING_OPTIONAL)
    {
        uint8_t* obj_start = acontext->alloc_ptr;
        assert(start >= obj_start);
        uint8_t* obj_end = obj_start + size - plug_skew;
        assert(obj_end >= clear_start);

        // if clearing at the object start, clear the syncblock.
        if(obj_start == start)
        {
            *(PTR_PTR)clear_start = 0;
        }
        // skip the rest of the object
        dprintf(3, ("zeroing optional: skipping object at %p->%p(%zd)",
            clear_start, obj_end, obj_end - clear_start));
        clear_start = obj_end;
    }

    // fetch the ephemeral_heap_segment *before* we release the msl
    // - ephemeral_heap_segment may change due to other threads allocating
    heap_segment* gen0_segment = ephemeral_heap_segment;

#ifdef BACKGROUND_GC
    {
        if (uoh_p && gc_heap::background_running_p())
        {
            uint8_t* obj = acontext->alloc_ptr;
            uint8_t* result = obj;
            uint8_t* current_lowest_address = background_saved_lowest_address;
            uint8_t* current_highest_address = background_saved_highest_address;

            if (current_c_gc_state == c_gc_state_planning)
            {
                dprintf (3, ("Concurrent allocation of a large object %zx",
                            (size_t)obj));
                //mark the new block specially so we know it is a new object
                if ((result < current_highest_address) && (result >= current_lowest_address))
                {
#ifdef DOUBLY_LINKED_FL
                    heap_segment* seg = seg_mapping_table_segment_of (result);
                    // if bgc_allocated is 0 it means it was allocated during bgc sweep,
                    // and since sweep does not look at this seg we cannot set the mark array bit.
                    uint8_t* background_allocated = heap_segment_background_allocated(seg);
                    if (background_allocated != 0)
#endif //DOUBLY_LINKED_FL
                    {
                        dprintf(3, ("Setting mark bit at address %zx",
                            (size_t)(&mark_array[mark_word_of(result)])));

                        mark_array_set_marked(result);
                    }
                }
            }
        }
    }
#endif //BACKGROUND_GC

    // check if space to clear is all dirty from prior use or only partially
    if ((seg == 0) || (clear_limit <= heap_segment_used (seg)))
    {
        add_saved_spinlock_info (uoh_p, me_release, mt_clr_mem, msl_entered);
        leave_spin_lock (msl);

        if (clear_start < clear_limit)
        {
            dprintf(3, ("clearing memory at %p for %zd bytes", clear_start, clear_limit - clear_start));
            memclr(clear_start, clear_limit - clear_start);
        }
    }
    else
    {
        // we only need to clear [clear_start, used) and only if clear_start < used
        uint8_t* used = heap_segment_used (seg);
        heap_segment_used (seg) = clear_limit;

        add_saved_spinlock_info (uoh_p, me_release, mt_clr_mem, msl_entered);
        leave_spin_lock (msl);

        if (clear_start < used)
        {
            if (used != saved_used)
            {
                FATAL_GC_ERROR();
            }

            dprintf (2, ("clearing memory before used at %p for %zd bytes", clear_start, used - clear_start));
            memclr (clear_start, used - clear_start);
        }
    }

#ifdef FEATURE_EVENT_TRACE
    if (fire_event_p)
    {
        fire_etw_allocation_event (etw_allocation_amount, gen_number, acontext->alloc_ptr, size);
    }
#endif //FEATURE_EVENT_TRACE

    //this portion can be done after we release the lock
    if (seg == gen0_segment ||
       ((seg == nullptr) && (gen_number == 0) && (limit_size >= CLR_SIZE / 2)))
    {
        if (gen0_must_clear_bricks > 0)
        {
            //set the brick table to speed up find_object
            size_t b = brick_of (acontext->alloc_ptr);
            set_brick (b, acontext->alloc_ptr - brick_address (b));
            b++;
            dprintf (3, ("Allocation Clearing bricks [%zx, %zx[",
                         b, brick_of (align_on_brick (start + limit_size))));
            volatile short* x = &brick_table [b];
            short* end_x = &brick_table [brick_of (align_on_brick (start + limit_size))];

            for (;x < end_x;x++)
                *x = -1;
        }
        else
        {
            gen0_bricks_cleared = FALSE;
        }
    }

    // verifying the memory is completely cleared.
    //if (!(flags & GC_ALLOC_ZEROING_OPTIONAL))
    //{
    //    verify_mem_cleared(start - plug_skew, limit_size);
    //}
}

size_t gc_heap::new_allocation_limit (size_t size, size_t physical_limit, int gen_number)
{
    dynamic_data* dd = dynamic_data_of (gen_number);
    ptrdiff_t new_alloc = dd_new_allocation (dd);
    assert (new_alloc == (ptrdiff_t)Align (new_alloc, get_alignment_constant (gen_number < uoh_start_generation)));

    ptrdiff_t logical_limit = max (new_alloc, (ptrdiff_t)size);
    size_t limit = min (logical_limit, (ptrdiff_t)physical_limit);
    assert (limit == Align (limit, get_alignment_constant (gen_number <= max_generation)));

    return limit;
}

size_t gc_heap::limit_from_size (size_t size, uint32_t flags, size_t physical_limit, int gen_number,
                                 int align_const)
{
    size_t padded_size = size + Align (min_obj_size, align_const);
    // for LOH this is not true...we could select a physical_limit that's exactly the same
    // as size.
    assert ((gen_number != 0) || (physical_limit >= padded_size));

    // For SOH if the size asked for is very small, we want to allocate more than just what's asked for if possible.
    // Unless we were told not to clean, then we will not force it.
    size_t min_size_to_allocate = ((gen_number == 0 && !(flags & GC_ALLOC_ZEROING_OPTIONAL)) ? allocation_quantum : 0);

    size_t desired_size_to_allocate  = max (padded_size, min_size_to_allocate);
    size_t new_physical_limit = min (physical_limit, desired_size_to_allocate);

    size_t new_limit = new_allocation_limit (padded_size,
                                             new_physical_limit,
                                             gen_number);
    assert (new_limit >= (size + Align (min_obj_size, align_const)));
    dprintf (3, ("h%d requested to allocate %zd bytes, actual size is %zd, phy limit: %zd",
        heap_number, size, new_limit, physical_limit));
    return new_limit;
}

void gc_heap::add_to_oom_history_per_heap()
{
    oom_history* current_hist = &oomhist_per_heap[oomhist_index_per_heap];
    memcpy (current_hist, &oom_info, sizeof (oom_info));
    oomhist_index_per_heap++;
    if (oomhist_index_per_heap == max_oom_history_count)
    {
        oomhist_index_per_heap = 0;
    }
}

void gc_heap::handle_oom (oom_reason reason, size_t alloc_size,
                          uint8_t* allocated, uint8_t* reserved)
{
    if (reason == oom_budget)
    {
        alloc_size = dd_min_size (dynamic_data_of (0)) / 2;
    }

    if ((reason == oom_budget) && ((!fgm_result.loh_p) && (fgm_result.fgm != fgm_no_failure)))
    {
        // This means during the last GC we needed to reserve and/or commit more memory
        // but we couldn't. We proceeded with the GC and ended up not having enough
        // memory at the end. This is a legitimate OOM situtation. Otherwise we
        // probably made a mistake and didn't expand the heap when we should have.
        reason = oom_low_mem;
    }

    oom_info.reason = reason;
    oom_info.allocated = allocated;
    oom_info.reserved = reserved;
    oom_info.alloc_size = alloc_size;
    oom_info.gc_index = settings.gc_index;
    oom_info.fgm = fgm_result.fgm;
    oom_info.size = fgm_result.size;
    oom_info.available_pagefile_mb = fgm_result.available_pagefile_mb;
    oom_info.loh_p = fgm_result.loh_p;

    add_to_oom_history_per_heap();
    fgm_result.fgm = fgm_no_failure;

    // Break early - before the more_space_lock is release so no other threads
    // could have allocated on the same heap when OOM happened.
    if (GCConfig::GetBreakOnOOM())
    {
        GCToOSInterface::DebugBreak();
    }
}

#ifdef BACKGROUND_GC
BOOL gc_heap::background_allowed_p()
{
    return ( gc_can_use_concurrent && ((settings.pause_mode == pause_interactive) || (settings.pause_mode == pause_sustained_low_latency)) );
}

#endif //BACKGROUND_GC

void gc_heap::check_for_full_gc (int gen_num, size_t size)
{
    BOOL should_notify = FALSE;
    // if we detect full gc because of the allocation budget specified this is TRUE;
    // it's FALSE if it's due to other factors.
    BOOL alloc_factor = TRUE;
    int n_initial = gen_num;
    BOOL local_blocking_collection = FALSE;
    BOOL local_elevation_requested = FALSE;
    int new_alloc_remain_percent = 0;

    if (full_gc_approach_event_set)
    {
        return;
    }

    if (gen_num < max_generation)
    {
        gen_num = max_generation;
    }

    dynamic_data* dd_full = dynamic_data_of (gen_num);
    ptrdiff_t new_alloc_remain = 0;
    uint32_t pct = (gen_num >= uoh_start_generation) ? fgn_loh_percent : fgn_maxgen_percent;

    for (int gen_index = 0; gen_index < total_generation_count; gen_index++)
    {
        dprintf (2, ("FGN: h#%d: gen%d: %zd(%zd)",
                     heap_number, gen_index,
                     dd_new_allocation (dynamic_data_of (gen_index)),
                     dd_desired_allocation (dynamic_data_of (gen_index))));
    }

    // For small object allocations we only check every fgn_check_quantum bytes.
    if (n_initial == 0)
    {
        dprintf (2, ("FGN: gen0 last recorded alloc: %zd", fgn_last_alloc));
        dynamic_data* dd_0 = dynamic_data_of (n_initial);
        if (((fgn_last_alloc - dd_new_allocation (dd_0)) < fgn_check_quantum) &&
            (dd_new_allocation (dd_0) >= 0))
        {
            return;
        }
        else
        {
            fgn_last_alloc = dd_new_allocation (dd_0);
            dprintf (2, ("FGN: gen0 last recorded alloc is now: %zd", fgn_last_alloc));
        }

        // We don't consider the size that came from soh 'cause it doesn't contribute to the
        // gen2 budget.
        size = 0;
    }

    int n = 0;
    for (int i = 1; i <= max_generation; i++)
    {
            if (get_new_allocation (i) <= 0)
            {
                n = i;
            }
            else
                break;
    }

    dprintf (2, ("FGN: h#%d: gen%d budget exceeded", heap_number, n));
    if (gen_num == max_generation)
    {
        // If it's small object heap we should first see if we will even be looking at gen2 budget
        // in the next GC or not. If not we should go directly to checking other factors.
        if (n < (max_generation - 1))
        {
            goto check_other_factors;
        }
    }

    new_alloc_remain = dd_new_allocation (dd_full) - size;

    new_alloc_remain_percent = (int)(((float)(new_alloc_remain) / (float)dd_desired_allocation (dd_full)) * 100);

    dprintf (2, ("FGN: alloc threshold for gen%d is %d%%, current threshold is %d%%",
                 gen_num, pct, new_alloc_remain_percent));

    if (new_alloc_remain_percent <= (int)pct)
    {
#ifdef BACKGROUND_GC
        // If background GC is enabled, we still want to check whether this will
        // be a blocking GC or not because we only want to notify when it's a
        // blocking full GC.
        if (background_allowed_p())
        {
            goto check_other_factors;
        }
#endif //BACKGROUND_GC

        should_notify = TRUE;
        goto done;
    }

check_other_factors:

    dprintf (2, ("FGC: checking other factors"));
    n = generation_to_condemn (n,
                               &local_blocking_collection,
                               &local_elevation_requested,
                               TRUE);

    if (local_elevation_requested && (n == max_generation))
    {
        if (settings.should_lock_elevation)
        {
            int local_elevation_locked_count = settings.elevation_locked_count + 1;
            if (local_elevation_locked_count != 6)
            {
                dprintf (2, ("FGN: lock count is %d - Condemning max_generation-1",
                    local_elevation_locked_count));
                n = max_generation - 1;
            }
        }
    }

    dprintf (2, ("FGN: we estimate gen%d will be collected", n));

#ifdef BACKGROUND_GC
    // When background GC is enabled it decreases the accuracy of our predictability -
    // by the time the GC happens, we may not be under BGC anymore. If we try to
    // predict often enough it should be ok.
    if ((n == max_generation) &&
        (gc_heap::background_running_p()))
    {
        n = max_generation - 1;
        dprintf (2, ("FGN: bgc - 1 instead of 2"));
    }

    if ((n == max_generation) && !local_blocking_collection)
    {
        if (!background_allowed_p())
        {
            local_blocking_collection = TRUE;
        }
    }
#endif //BACKGROUND_GC

    dprintf (2, ("FGN: we estimate gen%d will be collected: %s",
                       n,
                       (local_blocking_collection ? "blocking" : "background")));

    if ((n == max_generation) && local_blocking_collection)
    {
        alloc_factor = FALSE;
        should_notify = TRUE;
        goto done;
    }

done:

    if (should_notify)
    {
        dprintf (2, ("FGN: gen%d detecting full GC approaching(%s) (GC#%zd) (%d%% left in gen%d)",
                     n_initial,
                     (alloc_factor ? "alloc" : "other"),
                     dd_collection_count (dynamic_data_of (0)),
                     new_alloc_remain_percent,
                     gen_num));

        send_full_gc_notification (n_initial, alloc_factor);
    }
}

void gc_heap::send_full_gc_notification (int gen_num, BOOL due_to_alloc_p)
{
    if (!full_gc_approach_event_set)
    {
        assert (full_gc_approach_event.IsValid());
        FIRE_EVENT(GCFullNotify_V1, gen_num, due_to_alloc_p);

        full_gc_end_event.Reset();
        full_gc_approach_event.Set();
        full_gc_approach_event_set = true;
    }
}

size_t gc_heap::get_full_compact_gc_count()
{
    return full_gc_counts[gc_type_compacting];
}

// DTREVIEW - we should check this in dt_low_ephemeral_space_p
// as well.
inline
BOOL gc_heap::short_on_end_of_seg (heap_segment* seg)
{
    uint8_t* allocated = heap_segment_allocated (seg);

#ifdef USE_REGIONS
    assert (end_gen0_region_space != uninitialized_end_gen0_region_space);
    BOOL sufficient_p = sufficient_space_regions_for_allocation (end_gen0_region_space, end_space_after_gc());
#else
    BOOL sufficient_p = sufficient_space_end_seg (allocated,
                                                  heap_segment_committed (seg),
                                                  heap_segment_reserved (seg),
                                                  end_space_after_gc());
#endif //USE_REGIONS
    if (!sufficient_p)
    {
        if (sufficient_gen0_space_p)
        {
            dprintf (GTC_LOG, ("gen0 has enough free space"));
        }

        sufficient_p = sufficient_gen0_space_p;
    }

    return !sufficient_p;
}

inline
BOOL gc_heap::a_fit_free_list_p (int gen_number,
                                 size_t size,
                                 alloc_context* acontext,
                                 uint32_t flags,
                                 int align_const)
{
    BOOL can_fit = FALSE;
    generation* gen = generation_of (gen_number);
    allocator* gen_allocator = generation_allocator (gen);

    for (unsigned int a_l_idx = gen_allocator->first_suitable_bucket(size); a_l_idx < gen_allocator->number_of_buckets(); a_l_idx++)
    {
        uint8_t* free_list = gen_allocator->alloc_list_head_of (a_l_idx);
        uint8_t* prev_free_item = 0;

        while (free_list != 0)
        {
            dprintf (3, ("considering free list %zx", (size_t)free_list));
            size_t free_list_size = unused_array_size (free_list);
            if ((size + Align (min_obj_size, align_const)) <= free_list_size)
            {
                dprintf (3, ("Found adequate unused area: [%zx, size: %zd",
                                (size_t)free_list, free_list_size));

                gen_allocator->unlink_item (a_l_idx, free_list, prev_free_item, FALSE);
                // We ask for more Align (min_obj_size)
                // to make sure that we can insert a free object
                // in adjust_limit will set the limit lower
                size_t limit = limit_from_size (size, flags, free_list_size, gen_number, align_const);
                dd_new_allocation (dynamic_data_of (gen_number)) -= limit;

                uint8_t*  remain = (free_list + limit);
                size_t remain_size = (free_list_size - limit);
                if (remain_size >= Align(min_free_list, align_const))
                {
                    make_unused_array (remain, remain_size);
                    gen_allocator->thread_item_front (remain, remain_size);
                    assert (remain_size >= Align (min_obj_size, align_const));
                }
                else
                {
                    //absorb the entire free list
                    limit += remain_size;
                }
                generation_free_list_space (gen) -= limit;
                assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);

                adjust_limit_clr (free_list, limit, size, acontext, flags, 0, align_const, gen_number);

                can_fit = TRUE;
                goto end;
            }
            else if (gen_allocator->discard_if_no_fit_p())
            {
                assert (prev_free_item == 0);
                dprintf (3, ("couldn't use this free area, discarding"));
                generation_free_obj_space (gen) += free_list_size;

                gen_allocator->unlink_item (a_l_idx, free_list, prev_free_item, FALSE);
                generation_free_list_space (gen) -= free_list_size;
                assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);
            }
            else
            {
                prev_free_item = free_list;
            }
            free_list = free_list_slot (free_list);
        }
    }
end:
    return can_fit;
}

#ifdef BACKGROUND_GC
void gc_heap::bgc_uoh_alloc_clr (uint8_t* alloc_start,
                                 size_t size,
                                 alloc_context* acontext,
                                 uint32_t flags,
                                 int gen_number,
                                 int align_const,
                                 int lock_index,
                                 BOOL check_used_p,
                                 heap_segment* seg)
{
    make_unused_array (alloc_start, size);
#ifdef DOUBLY_LINKED_FL
    clear_prev_bit (alloc_start, size);
#endif //DOUBLY_LINKED_FL

    size_t size_of_array_base = sizeof(ArrayBase);

    bgc_alloc_lock->uoh_alloc_done_with_index (lock_index);

    // clear memory while not holding the lock.
    size_t size_to_skip = size_of_array_base;
    size_t size_to_clear = size - size_to_skip - plug_skew;
    size_t saved_size_to_clear = size_to_clear;
    if (check_used_p)
    {
        uint8_t* end = alloc_start + size - plug_skew;
        uint8_t* used = heap_segment_used (seg);
        if (used < end)
        {
            if ((alloc_start + size_to_skip) < used)
            {
                size_to_clear = used - (alloc_start + size_to_skip);
            }
            else
            {
                size_to_clear = 0;
            }
            dprintf (2, ("bgc uoh: setting used to %p", end));
            heap_segment_used (seg) = end;
        }

        dprintf (2, ("bgc uoh: used: %p, alloc: %p, end of alloc: %p, clear %zd bytes",
                     used, alloc_start, end, size_to_clear));
    }
    else
    {
        dprintf (2, ("bgc uoh: [%p-[%p(%zd)", alloc_start, alloc_start+size, size));
    }

#ifdef VERIFY_HEAP
    // since we filled in 0xcc for free object when we verify heap,
    // we need to make sure we clear those bytes.
    if (GCConfig::GetHeapVerifyLevel() & GCConfig::HEAPVERIFY_GC)
    {
        if (size_to_clear < saved_size_to_clear)
        {
            size_to_clear = saved_size_to_clear;
        }
    }
#endif //VERIFY_HEAP

    size_t allocated_size = size - Align (min_obj_size, align_const);
    total_alloc_bytes_uoh += allocated_size;
    size_t etw_allocation_amount = 0;
    bool fire_event_p = update_alloc_info (gen_number, allocated_size, &etw_allocation_amount);

    dprintf (SPINLOCK_LOG, ("[%d]Lmsl to clear uoh obj", heap_number));
    add_saved_spinlock_info (true, me_release, mt_clr_large_mem, msl_entered);
    leave_spin_lock (&more_space_lock_uoh);

#ifdef FEATURE_EVENT_TRACE
    if (fire_event_p)
    {
        fire_etw_allocation_event (etw_allocation_amount, gen_number, alloc_start, size);
    }
#endif //FEATURE_EVENT_TRACE

    ((void**) alloc_start)[-1] = 0;     //clear the sync block
    if (!(flags & GC_ALLOC_ZEROING_OPTIONAL))
    {
        memclr(alloc_start + size_to_skip, size_to_clear);
    }

#ifdef MULTIPLE_HEAPS
    assert (heap_of (alloc_start) == this);
#endif // MULTIPLE_HEAPS

    bgc_alloc_lock->uoh_alloc_set (alloc_start);

    acontext->alloc_ptr = alloc_start;
    acontext->alloc_limit = (alloc_start + size - Align (min_obj_size, align_const));

    // need to clear the rest of the object before we hand it out.
    clear_unused_array(alloc_start, size);
}

#endif //BACKGROUND_GC

BOOL gc_heap::a_fit_free_list_uoh_p (size_t size,
                                       alloc_context* acontext,
                                       uint32_t flags,
                                       int align_const,
                                       int gen_number)
{
    BOOL can_fit = FALSE;
    generation* gen = generation_of (gen_number);
    allocator* allocator = generation_allocator (gen);

#ifdef FEATURE_LOH_COMPACTION
    size_t loh_pad = (gen_number == loh_generation) ? Align (loh_padding_obj_size, align_const) : 0;
#endif //FEATURE_LOH_COMPACTION

#ifdef BACKGROUND_GC
    int cookie = -1;
#endif //BACKGROUND_GC

    for (unsigned int a_l_idx = allocator->first_suitable_bucket(size); a_l_idx < allocator->number_of_buckets(); a_l_idx++)
    {
        uint8_t* free_list = allocator->alloc_list_head_of (a_l_idx);
        uint8_t* prev_free_item = 0;
        while (free_list != 0)
        {
            dprintf (3, ("considering free list %zx", (size_t)free_list));

            size_t free_list_size = unused_array_size(free_list);

            ptrdiff_t diff = free_list_size - size;

#ifdef FEATURE_LOH_COMPACTION
            diff -= loh_pad;
#endif //FEATURE_LOH_COMPACTION

            // must fit exactly or leave formattable space
            if ((diff == 0) || (diff >= (ptrdiff_t)Align (min_obj_size, align_const)))
            {
#ifdef BACKGROUND_GC
#ifdef MULTIPLE_HEAPS
                assert (heap_of (free_list) == this);
#endif // MULTIPLE_HEAPS

                cookie = bgc_alloc_lock->uoh_alloc_set (free_list);
                bgc_track_uoh_alloc();
#endif //BACKGROUND_GC

                allocator->unlink_item (a_l_idx, free_list, prev_free_item, FALSE);
                remove_gen_free (gen_number, free_list_size);

                // Subtract min obj size because limit_from_size adds it. Not needed for LOH
                size_t limit = limit_from_size (size - Align(min_obj_size, align_const), flags, free_list_size,
                                                gen_number, align_const);
                dd_new_allocation (dynamic_data_of (gen_number)) -= limit;

                size_t saved_free_list_size = free_list_size;
#ifdef FEATURE_LOH_COMPACTION
                if (loh_pad)
                {
                    make_unused_array (free_list, loh_pad);
                    generation_free_obj_space (gen) += loh_pad;
                    limit -= loh_pad;
                    free_list += loh_pad;
                    free_list_size -= loh_pad;
                }
#endif //FEATURE_LOH_COMPACTION

                uint8_t*  remain = (free_list + limit);
                size_t remain_size = (free_list_size - limit);
                if (remain_size != 0)
                {
                    assert (remain_size >= Align (min_obj_size, align_const));
                    make_unused_array (remain, remain_size);
                }
                if (remain_size >= Align(min_free_list, align_const))
                {
                    uoh_thread_gap_front (remain, remain_size, gen);
                    add_gen_free (gen_number, remain_size);
                    assert (remain_size >= Align (min_obj_size, align_const));
                }
                else
                {
                    generation_free_obj_space (gen) += remain_size;
                }
                generation_free_list_space (gen) -= saved_free_list_size;
                assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);
                generation_free_list_allocated (gen) += limit;

                dprintf (3, ("found fit on loh at %p", free_list));
#ifdef BACKGROUND_GC
                if (cookie != -1)
                {
                    bgc_uoh_alloc_clr (free_list, limit, acontext, flags, gen_number, align_const, cookie, FALSE, 0);
                }
                else
#endif //BACKGROUND_GC
                {
                    adjust_limit_clr (free_list, limit, size, acontext, flags, 0, align_const, gen_number);
                }

                //fix the limit to compensate for adjust_limit_clr making it too short
                acontext->alloc_limit += Align (min_obj_size, align_const);
                can_fit = TRUE;
                goto exit;
            }
            prev_free_item = free_list;
            free_list = free_list_slot (free_list);
        }
    }
exit:
    return can_fit;
}

BOOL gc_heap::a_fit_segment_end_p (int gen_number,
                                   heap_segment* seg,
                                   size_t size,
                                   alloc_context* acontext,
                                   uint32_t flags,
                                   int align_const,
                                   BOOL* commit_failed_p)
{
    *commit_failed_p = FALSE;
    size_t limit = 0;
    bool hard_limit_short_seg_end_p = false;
#ifdef BACKGROUND_GC
    int cookie = -1;
#endif //BACKGROUND_GC

    uint8_t*& allocated = ((gen_number == 0) ?
                                    alloc_allocated :
                                    heap_segment_allocated(seg));

    size_t pad = Align (min_obj_size, align_const);

#ifdef FEATURE_LOH_COMPACTION
    size_t loh_pad = Align (loh_padding_obj_size, align_const);
    if (gen_number == loh_generation)
    {
        pad += loh_pad;
    }
#endif //FEATURE_LOH_COMPACTION

    uint8_t* end = heap_segment_committed (seg) - pad;

    if (a_size_fit_p (size, allocated, end, align_const))
    {
        limit = limit_from_size (size,
                                 flags,
                                 (end - allocated),
                                 gen_number, align_const);
        goto found_fit;
    }

    end = heap_segment_reserved (seg) - pad;

    if ((heap_segment_reserved (seg) != heap_segment_committed (seg)) && (a_size_fit_p (size, allocated, end, align_const)))
    {
        limit = limit_from_size (size,
                                 flags,
                                 (end - allocated),
                                 gen_number, align_const);

        if (grow_heap_segment (seg, (allocated + limit), &hard_limit_short_seg_end_p))
        {
            goto found_fit;
        }

        else
        {
#ifdef USE_REGIONS
            *commit_failed_p = TRUE;
#else
            if (!hard_limit_short_seg_end_p)
            {
                dprintf (2, ("can't grow segment, doing a full gc"));
                *commit_failed_p = TRUE;
            }
            else
            {
                assert (heap_hard_limit);
            }
#endif // USE_REGIONS
        }
    }

    goto found_no_fit;

found_fit:
    dd_new_allocation (dynamic_data_of (gen_number)) -= limit;

#ifdef BACKGROUND_GC
    if (gen_number != 0)
    {
#ifdef MULTIPLE_HEAPS
        assert (heap_of (allocated) == this);
#endif // MULTIPLE_HEAPS

        cookie = bgc_alloc_lock->uoh_alloc_set (allocated);
        bgc_track_uoh_alloc();
    }
#endif //BACKGROUND_GC

#ifdef FEATURE_LOH_COMPACTION
    if (gen_number == loh_generation)
    {
        make_unused_array (allocated, loh_pad);
        generation_free_obj_space (generation_of (gen_number)) += loh_pad;
        allocated += loh_pad;
        limit -= loh_pad;
    }
#endif //FEATURE_LOH_COMPACTION

#if defined (VERIFY_HEAP) && defined (_DEBUG)
    // we are responsible for cleaning the syncblock and we will do it later
    // as a part of cleanup routine and when not holding the heap lock.
    // However, once we move "allocated" forward and if another thread initiate verification of
    // the previous object, it may consider the syncblock in the "next" eligible for validation.
    // (see also: object.cpp/Object::ValidateInner)
    // Make sure it will see cleaned up state to prevent triggering occasional verification failures.
    // And make sure the write happens before updating "allocated"
    ((void**)allocated)[-1] = 0;    // clear the sync block
    VOLATILE_MEMORY_BARRIER();
#endif //VERIFY_HEAP && _DEBUG

    uint8_t* old_alloc;
    old_alloc = allocated;
    dprintf (3, ("found fit at end of seg: %p", old_alloc));

#ifdef BACKGROUND_GC
    if (cookie != -1)
    {
        bgc_record_uoh_end_seg_allocation (gen_number, limit);
        allocated += limit;
        bgc_uoh_alloc_clr (old_alloc, limit, acontext, flags, gen_number, align_const, cookie, TRUE, seg);
    }
    else
#endif //BACKGROUND_GC
    {
        // In a contiguous AC case with GC_ALLOC_ZEROING_OPTIONAL, deduct unspent space from the limit to
        // clear only what is necessary.
        if ((flags & GC_ALLOC_ZEROING_OPTIONAL) &&
            ((allocated == acontext->alloc_limit) ||
             (allocated == (acontext->alloc_limit + Align (min_obj_size, align_const)))))
        {
            assert(gen_number == 0);
            assert(allocated > acontext->alloc_ptr);

            size_t extra = allocated - acontext->alloc_ptr;
            limit -= extra;

            // Since we are not consuming all the memory we already deducted from the budget,
            // we should put the extra back.
            dynamic_data* dd = dynamic_data_of (0);
            dd_new_allocation (dd) += extra;

            // add space for an AC continuity divider
            limit += Align(min_obj_size, align_const);
        }

#ifdef BACKGROUND_GC
        bgc_record_uoh_end_seg_allocation (gen_number, limit);
#endif

        allocated += limit;
        adjust_limit_clr (old_alloc, limit, size, acontext, flags, seg, align_const, gen_number);
    }

    return TRUE;

found_no_fit:

    return FALSE;
}

BOOL gc_heap::uoh_a_fit_segment_end_p (int gen_number,
                                       size_t size,
                                       alloc_context* acontext,
                                       uint32_t flags,
                                       int align_const,
                                       BOOL* commit_failed_p,
                                       oom_reason* oom_r)
{
    *commit_failed_p = FALSE;

    generation* gen = generation_of (gen_number);
    heap_segment* seg = generation_allocation_segment (gen);
    BOOL can_allocate_p = FALSE;

    while (seg)
    {
#ifdef BACKGROUND_GC
        if (seg->flags & heap_segment_flags_uoh_delete)
        {
            dprintf (3, ("h%d skipping seg %zx to be deleted", heap_number, (size_t)seg));
        }
        else
#endif //BACKGROUND_GC
        {
            if (a_fit_segment_end_p (gen_number, seg, (size - Align (min_obj_size, align_const)),
                                        acontext, flags, align_const, commit_failed_p))
            {
                acontext->alloc_limit += Align (min_obj_size, align_const);
                can_allocate_p = TRUE;
                break;
            }

            if (*commit_failed_p)
            {
                *oom_r = oom_cant_commit;
                break;
            }
        }

        seg = heap_segment_next_rw (seg);
    }

    if (can_allocate_p)
    {
        generation_end_seg_allocated (gen) += size;
    }

    return can_allocate_p;
}

#ifdef BACKGROUND_GC
inline
enter_msl_status gc_heap::wait_for_background (alloc_wait_reason awr, bool loh_p)
{
    GCSpinLock* msl = loh_p ? &more_space_lock_uoh : &more_space_lock_soh;
    enter_msl_status msl_status = msl_entered;

    dprintf (2, ("BGC is already in progress, waiting for it to finish"));
    add_saved_spinlock_info (loh_p, me_release, mt_wait_bgc, msl_status);
    leave_spin_lock (msl);
    background_gc_wait (awr);
    msl_status = enter_spin_lock_msl (msl);
    add_saved_spinlock_info (loh_p, me_acquire, mt_wait_bgc, msl_status);

    return msl_status;
}

bool gc_heap::wait_for_bgc_high_memory (alloc_wait_reason awr, bool loh_p, enter_msl_status* msl_status)
{
    bool wait_p = false;
    if (gc_heap::background_running_p())
    {
        uint32_t memory_load;
        get_memory_info (&memory_load);
        if (memory_load >= m_high_memory_load_th)
        {
            wait_p = true;
            dprintf (GTC_LOG, ("high mem - wait for BGC to finish, wait reason: %d", awr));
            *msl_status = wait_for_background (awr, loh_p);
        }
    }

    return wait_p;
}

#endif //BACKGROUND_GC

// We request to trigger an ephemeral GC but we may get a full compacting GC.
// return TRUE if that's the case.
BOOL gc_heap::trigger_ephemeral_gc (gc_reason gr, enter_msl_status* msl_status)
{
#ifdef BACKGROUND_GC
    wait_for_bgc_high_memory (awr_loh_oos_bgc, false, msl_status);
    if (*msl_status == msl_retry_different_heap) return FALSE;
#endif //BACKGROUND_GC

    BOOL did_full_compact_gc = FALSE;

    dprintf (1, ("h%d triggering a gen1 GC", heap_number));
    size_t last_full_compact_gc_count = get_full_compact_gc_count();
    vm_heap->GarbageCollectGeneration(max_generation - 1, gr);

#ifdef MULTIPLE_HEAPS
    *msl_status = enter_spin_lock_msl (&more_space_lock_soh);
    if (*msl_status == msl_retry_different_heap) return FALSE;
    add_saved_spinlock_info (false, me_acquire, mt_t_eph_gc, *msl_status);
#endif //MULTIPLE_HEAPS

    size_t current_full_compact_gc_count = get_full_compact_gc_count();

    if (current_full_compact_gc_count > last_full_compact_gc_count)
    {
        dprintf (2, ("attempted to trigger an ephemeral GC and got a full compacting GC"));
        did_full_compact_gc = TRUE;
    }

    return did_full_compact_gc;
}

BOOL gc_heap::soh_try_fit (int gen_number,
                           size_t size,
                           alloc_context* acontext,
                           uint32_t flags,
                           int align_const,
                           BOOL* commit_failed_p,
                           BOOL* short_seg_end_p)
{
    BOOL can_allocate = TRUE;
    if (short_seg_end_p)
    {
        *short_seg_end_p = FALSE;
    }

    can_allocate = a_fit_free_list_p (gen_number, size, acontext, flags, align_const);
    if (!can_allocate)
    {
        if (short_seg_end_p)
        {
            *short_seg_end_p = short_on_end_of_seg (ephemeral_heap_segment);
        }
        // If the caller doesn't care, we always try to fit at the end of seg;
        // otherwise we would only try if we are actually not short at end of seg.
        if (!short_seg_end_p || !(*short_seg_end_p))
        {
#ifdef USE_REGIONS
            while (ephemeral_heap_segment)
#endif //USE_REGIONS
            {
                can_allocate = a_fit_segment_end_p (gen_number, ephemeral_heap_segment, size,
                                                    acontext, flags, align_const, commit_failed_p);
#ifdef USE_REGIONS
                if (can_allocate)
                {
                    break;
                }

                dprintf (REGIONS_LOG, ("h%d fixing region %p end to alloc ptr: %p, alloc_allocated %p",
                    heap_number, heap_segment_mem (ephemeral_heap_segment), acontext->alloc_ptr,
                    alloc_allocated));

                fix_allocation_context (acontext, TRUE, FALSE);
                fix_youngest_allocation_area();

                heap_segment* next_seg = heap_segment_next (ephemeral_heap_segment);
                bool new_seg = false;

                if (!next_seg)
                {
                    assert (ephemeral_heap_segment == generation_tail_region (generation_of (gen_number)));
                    next_seg = get_new_region (gen_number);
                    new_seg = true;
                }

                if (next_seg)
                {
                    dprintf (REGIONS_LOG, ("eph seg %p -> next %p",
                        heap_segment_mem (ephemeral_heap_segment), heap_segment_mem (next_seg)));
                    ephemeral_heap_segment = next_seg;
                    if (new_seg)
                    {
                        GCToEEInterface::DiagAddNewRegion(
                            heap_segment_gen_num (next_seg),
                            heap_segment_mem (next_seg),
                            heap_segment_allocated (next_seg),
                            heap_segment_reserved (next_seg)
                        );
                    }
                }
                else
                {
                    *commit_failed_p = TRUE;
                    dprintf (REGIONS_LOG, ("couldn't get a new ephemeral region"));
                    return FALSE;
                }

                alloc_allocated = heap_segment_allocated (ephemeral_heap_segment);
                dprintf (REGIONS_LOG, ("h%d alloc_allocated is now %p", heap_number, alloc_allocated));
#endif //USE_REGIONS
            }
        }
    }

    return can_allocate;
}

allocation_state gc_heap::allocate_soh (int gen_number,
                                          size_t size,
                                          alloc_context* acontext,
                                          uint32_t flags,
                                          int align_const)
{
    enter_msl_status msl_status = msl_entered;

#if defined (BACKGROUND_GC) && !defined (MULTIPLE_HEAPS)
    if (gc_heap::background_running_p())
    {
        background_soh_alloc_count++;
        if ((background_soh_alloc_count % bgc_alloc_spin_count) == 0)
        {
            add_saved_spinlock_info (false, me_release, mt_alloc_small, msl_status);
            leave_spin_lock (&more_space_lock_soh);
            bool cooperative_mode = enable_preemptive();
            GCToOSInterface::Sleep (bgc_alloc_spin);
            disable_preemptive (cooperative_mode);

            msl_status = enter_spin_lock_msl (&more_space_lock_soh);
            if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

            add_saved_spinlock_info (false, me_acquire, mt_alloc_small, msl_status);
        }
        else
        {
            //GCToOSInterface::YieldThread (0);
        }
    }
#endif //BACKGROUND_GC && !MULTIPLE_HEAPS

    gc_reason gr = reason_oos_soh;
    oom_reason oom_r = oom_no_failure;

    // No variable values should be "carried over" from one state to the other.
    // That's why there are local variable for each state

    allocation_state soh_alloc_state = a_state_start;

    // If we can get a new seg it means allocation will succeed.
    while (1)
    {
        dprintf (3, ("[h%d]soh state is %s", heap_number, allocation_state_str[soh_alloc_state]));

        switch (soh_alloc_state)
        {
            case a_state_can_allocate:
            case a_state_cant_allocate:
            {
                goto exit;
            }
            case a_state_start:
            {
                soh_alloc_state = a_state_try_fit;
                break;
            }
            case a_state_try_fit:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;

                can_use_existing_p = soh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p,
                                                  NULL);
                soh_alloc_state = (can_use_existing_p ?
                                        a_state_can_allocate :
                                        (commit_failed_p ?
                                            a_state_trigger_full_compact_gc :
                                            a_state_trigger_ephemeral_gc));
                break;
            }
            case a_state_try_fit_after_bgc:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;
                BOOL short_seg_end_p = FALSE;

                can_use_existing_p = soh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p,
                                                  &short_seg_end_p);
                soh_alloc_state = (can_use_existing_p ?
                                        a_state_can_allocate :
                                        (short_seg_end_p ?
                                            a_state_trigger_2nd_ephemeral_gc :
                                            a_state_trigger_full_compact_gc));
                break;
            }
            case a_state_try_fit_after_cg:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;
                BOOL short_seg_end_p = FALSE;

                can_use_existing_p = soh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p,
                                                  &short_seg_end_p);

                if (can_use_existing_p)
                {
                    soh_alloc_state = a_state_can_allocate;
                }
#ifdef MULTIPLE_HEAPS
                else if (gen0_allocated_after_gc_p)
                {
                    // some other threads already grabbed the more space lock and allocated
                    // so we should attempt an ephemeral GC again.
                    soh_alloc_state = a_state_trigger_ephemeral_gc;
                }
#endif //MULTIPLE_HEAPS
                else if (short_seg_end_p)
                {
                    soh_alloc_state = a_state_cant_allocate;
                    oom_r = oom_budget;
                }
                else
                {
                    assert (commit_failed_p || heap_hard_limit);
                    soh_alloc_state = a_state_cant_allocate;
                    oom_r = oom_cant_commit;
                }
                break;
            }
            case a_state_check_and_wait_for_bgc:
            {
                BOOL bgc_in_progress_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                bgc_in_progress_p = check_and_wait_for_bgc (awr_gen0_oos_bgc, &did_full_compacting_gc, false, &msl_status);
                if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

                soh_alloc_state = (did_full_compacting_gc ?
                                        a_state_try_fit_after_cg :
                                        a_state_try_fit_after_bgc);
                break;
            }
            case a_state_trigger_ephemeral_gc:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;
                BOOL short_seg_end_p = FALSE;
                BOOL bgc_in_progress_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                did_full_compacting_gc = trigger_ephemeral_gc (gr, &msl_status);
                if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

                if (did_full_compacting_gc)
                {
                    soh_alloc_state = a_state_try_fit_after_cg;
                }
                else
                {
                    can_use_existing_p = soh_try_fit (gen_number, size, acontext, flags,
                                                      align_const, &commit_failed_p,
                                                      &short_seg_end_p);
#ifdef BACKGROUND_GC
                    bgc_in_progress_p = gc_heap::background_running_p();
#endif //BACKGROUND_GC

                    if (can_use_existing_p)
                    {
                        soh_alloc_state = a_state_can_allocate;
                    }
                    else
                    {
                        if (short_seg_end_p)
                        {
#ifndef USE_REGIONS
                            if (should_expand_in_full_gc)
                            {
                                dprintf (2, ("gen1 GC wanted to expand!"));
                                soh_alloc_state = a_state_trigger_full_compact_gc;
                            }
                            else
#endif //!USE_REGIONS
                            {
                                soh_alloc_state = (bgc_in_progress_p ?
                                                        a_state_check_and_wait_for_bgc :
                                                        a_state_trigger_full_compact_gc);
                            }
                        }
                        else if (commit_failed_p)
                        {
                            soh_alloc_state = a_state_trigger_full_compact_gc;
                        }
                        else
                        {
#ifdef MULTIPLE_HEAPS
                            // some other threads already grabbed the more space lock and allocated
                            // so we should attempt an ephemeral GC again.
                            assert (gen0_allocated_after_gc_p);
                            soh_alloc_state = a_state_trigger_ephemeral_gc;
#else //MULTIPLE_HEAPS
                            assert (!"shouldn't get here");
#endif //MULTIPLE_HEAPS
                        }
                    }
                }
                break;
            }
            case a_state_trigger_2nd_ephemeral_gc:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;
                BOOL short_seg_end_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                did_full_compacting_gc = trigger_ephemeral_gc (gr, &msl_status);
                if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

                if (did_full_compacting_gc)
                {
                    soh_alloc_state = a_state_try_fit_after_cg;
                }
                else
                {
                    can_use_existing_p = soh_try_fit (gen_number, size, acontext, flags,
                                                      align_const, &commit_failed_p,
                                                      &short_seg_end_p);
                    if (short_seg_end_p || commit_failed_p)
                    {
                        soh_alloc_state = a_state_trigger_full_compact_gc;
                    }
                    else
                    {
                        assert (can_use_existing_p);
                        soh_alloc_state = a_state_can_allocate;
                    }
                }
                break;
            }
            case a_state_trigger_full_compact_gc:
            {
                if (fgn_maxgen_percent)
                {
                    dprintf (2, ("FGN: SOH doing last GC before we throw OOM"));
                    send_full_gc_notification (max_generation, FALSE);
                }

                BOOL got_full_compacting_gc = FALSE;

                got_full_compacting_gc = trigger_full_compact_gc (gr, &oom_r, false, &msl_status);
                if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

                soh_alloc_state = (got_full_compacting_gc ? a_state_try_fit_after_cg : a_state_cant_allocate);
                break;
            }
            default:
            {
                assert (!"Invalid state!");
                break;
            }
        }
    }

exit:
    if (soh_alloc_state == a_state_cant_allocate)
    {
        assert (oom_r != oom_no_failure);
        handle_oom (oom_r,
                    size,
                    heap_segment_allocated (ephemeral_heap_segment),
                    heap_segment_reserved (ephemeral_heap_segment));

        add_saved_spinlock_info (false, me_release, mt_alloc_small_cant, msl_entered);
        leave_spin_lock (&more_space_lock_soh);
    }

    assert ((soh_alloc_state == a_state_can_allocate) ||
            (soh_alloc_state == a_state_cant_allocate) ||
            (soh_alloc_state == a_state_retry_allocate));

    return soh_alloc_state;
}

size_t gc_heap::get_uoh_seg_size (size_t size)
{
    size_t default_seg_size =
#ifdef USE_REGIONS
        global_region_allocator.get_large_region_alignment();
#else
        min_uoh_segment_size;
#endif //USE_REGIONS
    size_t align_size =  default_seg_size;
    int align_const = get_alignment_constant (FALSE);
    size_t large_seg_size = align_on_page (
        max (default_seg_size,
            ((size + 2 * Align(min_obj_size, align_const) + OS_PAGE_SIZE +
            align_size) / align_size * align_size)));
    return large_seg_size;
}

BOOL gc_heap::uoh_get_new_seg (int gen_number,
                               size_t size,
                               BOOL* did_full_compact_gc,
                               oom_reason* oom_r,
                               enter_msl_status* msl_status)
{
    *did_full_compact_gc = FALSE;

    size_t seg_size = get_uoh_seg_size (size);

    heap_segment* new_seg = get_uoh_segment (gen_number, seg_size, did_full_compact_gc, msl_status);
    if (*msl_status == msl_retry_different_heap) return FALSE;

    if (new_seg && (gen_number == loh_generation))
    {
        loh_alloc_since_cg += seg_size;
    }
    else
    {
        *oom_r = oom_loh;
    }

    return (new_seg != 0);
}

// PERF TODO: this is too aggressive; and in hard limit we should
// count the actual allocated bytes instead of only updating it during
// getting a new seg.
BOOL gc_heap::retry_full_compact_gc (size_t size)
{
    size_t seg_size = get_uoh_seg_size (size);

    if (loh_alloc_since_cg >= (2 * (uint64_t)seg_size))
    {
        return TRUE;
    }

#ifdef MULTIPLE_HEAPS
    uint64_t total_alloc_size = 0;
    for (int i = 0; i < n_heaps; i++)
    {
        total_alloc_size += g_heaps[i]->loh_alloc_since_cg;
    }

    if (total_alloc_size >= (2 * (uint64_t)seg_size))
    {
        return TRUE;
    }
#endif //MULTIPLE_HEAPS

    return FALSE;
}

BOOL gc_heap::check_and_wait_for_bgc (alloc_wait_reason awr,
                                      BOOL* did_full_compact_gc,
                                      bool loh_p,
                                      enter_msl_status* msl_status)
{
    BOOL bgc_in_progress = FALSE;
    *did_full_compact_gc = FALSE;
#ifdef BACKGROUND_GC
    if (gc_heap::background_running_p())
    {
        bgc_in_progress = TRUE;
        size_t last_full_compact_gc_count = get_full_compact_gc_count();
        *msl_status = wait_for_background (awr, loh_p);
        size_t current_full_compact_gc_count = get_full_compact_gc_count();
        if (current_full_compact_gc_count > last_full_compact_gc_count)
        {
            *did_full_compact_gc = TRUE;
        }
    }
#endif //BACKGROUND_GC

    return bgc_in_progress;
}

BOOL gc_heap::uoh_try_fit (int gen_number,
                           size_t size,
                           alloc_context* acontext,
                           uint32_t flags,
                           int align_const,
                           BOOL* commit_failed_p,
                           oom_reason* oom_r)
{
    BOOL can_allocate = TRUE;

    if (!a_fit_free_list_uoh_p (size, acontext, flags, align_const, gen_number))
    {
        can_allocate = uoh_a_fit_segment_end_p (gen_number, size,
                                                acontext, flags, align_const,
                                                commit_failed_p, oom_r);

    }

    return can_allocate;
}

BOOL gc_heap::trigger_full_compact_gc (gc_reason gr,
                                       oom_reason* oom_r,
                                       bool loh_p,
                                       enter_msl_status* msl_status)
{
    BOOL did_full_compact_gc = FALSE;

    size_t last_full_compact_gc_count = get_full_compact_gc_count();

    // Set this so the next GC will be a full compacting GC.
    if (!last_gc_before_oom)
    {
        last_gc_before_oom = TRUE;
    }

#ifdef BACKGROUND_GC
    if (gc_heap::background_running_p())
    {
        *msl_status = wait_for_background (((gr == reason_oos_soh) ? awr_gen0_oos_bgc : awr_loh_oos_bgc), loh_p);
        dprintf (2, ("waited for BGC - done"));
        if (*msl_status == msl_retry_different_heap) return FALSE;
    }
#endif //BACKGROUND_GC

    GCSpinLock* msl = loh_p ? &more_space_lock_uoh : &more_space_lock_soh;
    size_t current_full_compact_gc_count = get_full_compact_gc_count();
    if (current_full_compact_gc_count > last_full_compact_gc_count)
    {
        dprintf (3, ("a full compacting GC triggered while waiting for BGC (%zd->%zd)", last_full_compact_gc_count, current_full_compact_gc_count));
        assert (current_full_compact_gc_count > last_full_compact_gc_count);
        did_full_compact_gc = TRUE;
        goto exit;
    }

    dprintf (3, ("h%d full GC", heap_number));

    *msl_status = trigger_gc_for_alloc (max_generation, gr, msl, loh_p, mt_t_full_gc);

    current_full_compact_gc_count = get_full_compact_gc_count();

    if (current_full_compact_gc_count == last_full_compact_gc_count)
    {
        dprintf (2, ("attempted to trigger a full compacting GC but didn't get it"));
        // We requested a full GC but didn't get because of the elevation logic
        // which means we should fail.
        *oom_r = oom_unproductive_full_gc;
    }
    else
    {
        dprintf (3, ("h%d: T full compacting GC (%zd->%zd)",
            heap_number,
            last_full_compact_gc_count,
            current_full_compact_gc_count));

        assert (current_full_compact_gc_count > last_full_compact_gc_count);
        did_full_compact_gc = TRUE;
    }

exit:
    return did_full_compact_gc;
}

#ifdef RECORD_LOH_STATE
void gc_heap::add_saved_loh_state (allocation_state loh_state_to_save, EEThreadId thread_id)
{
    // When the state is can_allocate we already have released the more
    // space lock. So we are not logging states here since this code
    // is not thread safe.
    if (loh_state_to_save != a_state_can_allocate)
    {
        last_loh_states[loh_state_index].alloc_state = loh_state_to_save;
        last_loh_states[loh_state_index].gc_index = VolatileLoadWithoutBarrier (&settings.gc_index);
        last_loh_states[loh_state_index].thread_id = thread_id;
        loh_state_index++;

        if (loh_state_index == max_saved_loh_states)
        {
            loh_state_index = 0;
        }

        assert (loh_state_index < max_saved_loh_states);
    }
}

#endif //RECORD_LOH_STATE

bool gc_heap::should_retry_other_heap (int gen_number, size_t size)
{
#ifdef MULTIPLE_HEAPS
    if (heap_hard_limit)
    {
        size_t min_size = dd_min_size (g_heaps[0]->dynamic_data_of (gen_number));
        size_t slack_space = max (commit_min_th, min_size);
        bool retry_p = ((current_total_committed + size) < (heap_hard_limit - slack_space));
        dprintf (1, ("%zd - %zd - total committed %zd - size %zd = %zd, %s",
            heap_hard_limit, slack_space, current_total_committed, size,
            (heap_hard_limit - slack_space - current_total_committed - size),
            (retry_p ? "retry" : "no retry")));
        return retry_p;
    }
    else
#endif //MULTIPLE_HEAPS
    {
        return false;
    }
}

#ifdef BACKGROUND_GC
uoh_allocation_action gc_heap::get_bgc_allocate_action (int gen_number)
{
    int uoh_idx = gen_number - uoh_start_generation;

    // We always allocate normally if the total size is small enough.
    if (bgc_uoh_current_size[uoh_idx] < (dd_min_size (dynamic_data_of (gen_number)) * 10))
    {
        return uoh_alloc_normal;
    }

#ifndef USE_REGIONS
    // This is legacy behavior for segments - segments' sizes are usually very stable. But for regions we could
    // have released a bunch of regions into the free pool during the last gen2 GC so checking the last UOH size
    // doesn't make sense.
    if (bgc_begin_uoh_size[uoh_idx] >= (2 * end_uoh_size[uoh_idx]))
    {
        dprintf (3, ("h%d alloc-ed too much before bgc started, last end %zd, this start %zd, wait",
            heap_number, end_uoh_size[uoh_idx], bgc_begin_uoh_size[uoh_idx]));
        return uoh_alloc_wait;
    }
#endif //USE_REGIONS

    size_t size_increased = bgc_uoh_current_size[uoh_idx] - bgc_begin_uoh_size[uoh_idx];
    float size_increased_ratio = (float)size_increased / (float)bgc_begin_uoh_size[uoh_idx];

    if (size_increased_ratio < bgc_uoh_inc_ratio_alloc_normal)
    {
        return uoh_alloc_normal;
    }
    else if (size_increased_ratio > bgc_uoh_inc_ratio_alloc_wait)
    {
        return uoh_alloc_wait;
    }
    else
    {
        return uoh_alloc_yield;
    }
}

void gc_heap::bgc_record_uoh_allocation(int gen_number, size_t size)
{
    assert((gen_number >= uoh_start_generation) && (gen_number < total_generation_count));

    int uoh_idx = gen_number - uoh_start_generation;

    if (gc_heap::background_running_p())
    {
        if (current_c_gc_state == c_gc_state_planning)
        {
            uoh_a_bgc_planning[uoh_idx] += size;
        }
        else
        {
            uoh_a_bgc_marking[uoh_idx] += size;
        }
    }
    else
    {
        uoh_a_no_bgc[uoh_idx] += size;
    }
}

void gc_heap::bgc_record_uoh_end_seg_allocation (int gen_number, size_t size)
{
    if ((gen_number >= uoh_start_generation) && gc_heap::background_running_p())
    {
        int uoh_idx = gen_number - uoh_start_generation;
        bgc_uoh_current_size[uoh_idx] += size;

#ifdef SIMPLE_DPRINTF
        dynamic_data* dd_uoh = dynamic_data_of (gen_number);
        size_t gen_size = generation_size (gen_number);
        dprintf (3, ("h%d g%d size is now %zd (inc-ed %zd), size is %zd (gen size is %zd), budget %.3fmb, new alloc %.3fmb",
            heap_number, gen_number, bgc_uoh_current_size[uoh_idx],
            (bgc_uoh_current_size[uoh_idx] - bgc_begin_uoh_size[uoh_idx]), size, gen_size,
            mb (dd_desired_allocation (dd_uoh)), (dd_new_allocation (dd_uoh) / 1000.0 / 1000.0)));
#endif //SIMPLE_DPRINTF
    }
}

#endif //BACKGROUND_GC

allocation_state gc_heap::allocate_uoh (int gen_number,
                                          size_t size,
                                          alloc_context* acontext,
                                          uint32_t flags,
                                          int align_const)
{
    enter_msl_status msl_status = msl_entered;

    // No variable values should be "carried over" from one state to the other.
    // That's why there are local variable for each state
    allocation_state uoh_alloc_state = a_state_start;

#ifdef SPINLOCK_HISTORY
    current_uoh_alloc_state = uoh_alloc_state;
#endif //SPINLOCK_HISTORY

#ifdef RECORD_LOH_STATE
    EEThreadId current_thread_id;
    current_thread_id.SetToCurrentThread ();
#endif //RECORD_LOH_STATE

#ifdef BACKGROUND_GC
    bgc_record_uoh_allocation(gen_number, size);

    if (gc_heap::background_running_p())
    {
        uoh_allocation_action action = get_bgc_allocate_action (gen_number);

        if (action == uoh_alloc_yield)
        {
            add_saved_spinlock_info (true, me_release, mt_alloc_large, msl_status);
            leave_spin_lock (&more_space_lock_uoh);
            bool cooperative_mode = enable_preemptive();
            GCToOSInterface::YieldThread (0);
            disable_preemptive (cooperative_mode);

            msl_status = enter_spin_lock_msl (&more_space_lock_uoh);
            if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;

            add_saved_spinlock_info (true, me_acquire, mt_alloc_large, msl_status);
            dprintf (SPINLOCK_LOG, ("[%d]spin Emsl uoh", heap_number));
        }
        else if (action == uoh_alloc_wait)
        {
            dynamic_data* dd_uoh = dynamic_data_of (loh_generation);
            dprintf (3, ("h%d WAIT loh begin %.3fmb, current size recorded is %.3fmb(begin+%.3fmb), budget %.3fmb, new alloc %.3fmb (alloc-ed %.3fmb)",
                heap_number, mb (bgc_begin_uoh_size[0]), mb (bgc_uoh_current_size[0]),
                mb (bgc_uoh_current_size[0] - bgc_begin_uoh_size[0]),
                mb (dd_desired_allocation (dd_uoh)), (dd_new_allocation (dd_uoh) / 1000.0 / 1000.0),
                mb (dd_desired_allocation (dd_uoh) - dd_new_allocation (dd_uoh))));

            msl_status = wait_for_background (awr_uoh_alloc_during_bgc, true);
            check_msl_status ("uoh a_state_acquire_seg", size);
        }
    }
#endif //BACKGROUND_GC

    gc_reason gr = reason_oos_loh;
    generation* gen = generation_of (gen_number);
    oom_reason oom_r = oom_no_failure;
    size_t current_full_compact_gc_count = 0;

    // If we can get a new seg it means allocation will succeed.
    while (1)
    {
        dprintf (3, ("[h%d]loh state is %s", heap_number, allocation_state_str[uoh_alloc_state]));

#ifdef SPINLOCK_HISTORY
        current_uoh_alloc_state = uoh_alloc_state;
#endif //SPINLOCK_HISTORY

#ifdef RECORD_LOH_STATE
        current_uoh_alloc_state = uoh_alloc_state;
        add_saved_loh_state (uoh_alloc_state, current_thread_id);
#endif //RECORD_LOH_STATE
        switch (uoh_alloc_state)
        {
            case a_state_can_allocate:
            case a_state_cant_allocate:
            {
                goto exit;
            }
            case a_state_start:
            {
                uoh_alloc_state = a_state_try_fit;
                break;
            }
            case a_state_try_fit:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;

                can_use_existing_p = uoh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p, &oom_r);
                uoh_alloc_state = (can_use_existing_p ?
                                        a_state_can_allocate :
                                        (commit_failed_p ?
                                            a_state_trigger_full_compact_gc :
                                            a_state_acquire_seg));
                assert ((uoh_alloc_state == a_state_can_allocate) == (acontext->alloc_ptr != 0));
                break;
            }
            case a_state_try_fit_new_seg:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;

                can_use_existing_p = uoh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p, &oom_r);
                // Even after we got a new seg it doesn't necessarily mean we can allocate,
                // another LOH allocating thread could have beat us to acquire the msl so
                // we need to try again.
                uoh_alloc_state = (can_use_existing_p ? a_state_can_allocate : a_state_try_fit);
                assert ((uoh_alloc_state == a_state_can_allocate) == (acontext->alloc_ptr != 0));
                break;
            }
            case a_state_try_fit_after_cg:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;

                can_use_existing_p = uoh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p, &oom_r);
                // If we failed to commit, we bail right away 'cause we already did a
                // full compacting GC.
                uoh_alloc_state = (can_use_existing_p ?
                                        a_state_can_allocate :
                                        (commit_failed_p ?
                                            a_state_cant_allocate :
                                            a_state_acquire_seg_after_cg));
                assert ((uoh_alloc_state == a_state_can_allocate) == (acontext->alloc_ptr != 0));
                break;
            }
            case a_state_try_fit_after_bgc:
            {
                BOOL commit_failed_p = FALSE;
                BOOL can_use_existing_p = FALSE;

                can_use_existing_p = uoh_try_fit (gen_number, size, acontext, flags,
                                                  align_const, &commit_failed_p, &oom_r);
                uoh_alloc_state = (can_use_existing_p ?
                                        a_state_can_allocate :
                                        (commit_failed_p ?
                                            a_state_trigger_full_compact_gc :
                                            a_state_acquire_seg_after_bgc));
                assert ((uoh_alloc_state == a_state_can_allocate) == (acontext->alloc_ptr != 0));
                break;
            }
            case a_state_acquire_seg:
            {
                BOOL can_get_new_seg_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                current_full_compact_gc_count = get_full_compact_gc_count();

                can_get_new_seg_p = uoh_get_new_seg (gen_number, size, &did_full_compacting_gc, &oom_r, &msl_status);
                check_msl_status ("uoh a_state_acquire_seg", size);

                uoh_alloc_state = (can_get_new_seg_p ?
                                        a_state_try_fit_new_seg :
                                        (did_full_compacting_gc ?
                                            a_state_check_retry_seg :
                                            a_state_check_and_wait_for_bgc));
                break;
            }
            case a_state_acquire_seg_after_cg:
            {
                BOOL can_get_new_seg_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                current_full_compact_gc_count = get_full_compact_gc_count();

                can_get_new_seg_p = uoh_get_new_seg (gen_number, size, &did_full_compacting_gc, &oom_r, &msl_status);
                check_msl_status ("uoh a_state_acquire_seg_after_cg", size);

                // Since we release the msl before we try to allocate a seg, other
                // threads could have allocated a bunch of segments before us so
                // we might need to retry.
                uoh_alloc_state = (can_get_new_seg_p ?
                                        a_state_try_fit_after_cg :
                                        a_state_check_retry_seg);
                break;
            }
            case a_state_acquire_seg_after_bgc:
            {
                BOOL can_get_new_seg_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                current_full_compact_gc_count = get_full_compact_gc_count();

                can_get_new_seg_p = uoh_get_new_seg (gen_number, size, &did_full_compacting_gc, &oom_r, &msl_status);
                check_msl_status ("uoh a_state_acquire_seg_after_bgc", size);

                uoh_alloc_state = (can_get_new_seg_p ?
                                        a_state_try_fit_new_seg :
                                        (did_full_compacting_gc ?
                                            a_state_check_retry_seg :
                                            a_state_trigger_full_compact_gc));
                assert ((uoh_alloc_state != a_state_cant_allocate) || (oom_r != oom_no_failure));
                break;
            }
            case a_state_check_and_wait_for_bgc:
            {
                BOOL bgc_in_progress_p = FALSE;
                BOOL did_full_compacting_gc = FALSE;

                bgc_in_progress_p = check_and_wait_for_bgc (awr_loh_oos_bgc, &did_full_compacting_gc, true, &msl_status);
                check_msl_status ("uoh a_state_check_and_wait_for_bgc", size);

                uoh_alloc_state = (!bgc_in_progress_p ?
                                        a_state_trigger_full_compact_gc :
                                        (did_full_compacting_gc ?
                                            a_state_try_fit_after_cg :
                                            a_state_try_fit_after_bgc));
                break;
            }
            case a_state_trigger_full_compact_gc:
            {
                if (fgn_maxgen_percent)
                {
                    dprintf (2, ("FGN: LOH doing last GC before we throw OOM"));
                    send_full_gc_notification (max_generation, FALSE);
                }

                BOOL got_full_compacting_gc = FALSE;

                got_full_compacting_gc = trigger_full_compact_gc (gr, &oom_r, true, &msl_status);
                check_msl_status ("uoh a_state_trigger_full_compact_gc", size);

                uoh_alloc_state = (got_full_compacting_gc ? a_state_try_fit_after_cg : a_state_cant_allocate);
                assert ((uoh_alloc_state != a_state_cant_allocate) || (oom_r != oom_no_failure));
                break;
            }
            case a_state_check_retry_seg:
            {
                BOOL should_retry_gc = retry_full_compact_gc (size);
                BOOL should_retry_get_seg = FALSE;
                if (!should_retry_gc)
                {
                    size_t last_full_compact_gc_count = current_full_compact_gc_count;
                    current_full_compact_gc_count = get_full_compact_gc_count();
                    if (current_full_compact_gc_count > last_full_compact_gc_count)
                    {
                        should_retry_get_seg = TRUE;
                    }
                }

                uoh_alloc_state = (should_retry_gc ?
                                        a_state_trigger_full_compact_gc :
                                        (should_retry_get_seg ?
                                            a_state_try_fit_after_cg :
                                            a_state_cant_allocate));
                assert ((uoh_alloc_state != a_state_cant_allocate) || (oom_r != oom_no_failure));
                break;
            }
            default:
            {
                assert (!"Invalid state!");
                break;
            }
        }
    }

exit:
    if (uoh_alloc_state == a_state_cant_allocate)
    {
        assert (oom_r != oom_no_failure);

        if ((oom_r != oom_cant_commit) && should_retry_other_heap (gen_number, size))
        {
            uoh_alloc_state = a_state_retry_allocate;
        }
        else
        {
            handle_oom (oom_r,
                        size,
                        0,
                        0);
        }
        add_saved_spinlock_info (true, me_release, mt_alloc_large_cant, msl_entered);
        leave_spin_lock (&more_space_lock_uoh);
    }

    assert ((uoh_alloc_state == a_state_can_allocate) ||
            (uoh_alloc_state == a_state_cant_allocate) ||
            (uoh_alloc_state == a_state_retry_allocate));
    return uoh_alloc_state;
}

// BGC's final mark phase will acquire the msl, so release it here and re-acquire.
enter_msl_status gc_heap::trigger_gc_for_alloc (int gen_number, gc_reason gr,
                                    GCSpinLock* msl, bool loh_p,
                                    msl_take_state take_state)
{
    enter_msl_status msl_status = msl_entered;

#ifdef BACKGROUND_GC
    if (loh_p)
    {
#ifdef MULTIPLE_HEAPS
#ifdef STRESS_DYNAMIC_HEAP_COUNT
        uoh_msl_before_gc_p = true;
#endif //STRESS_DYNAMIC_HEAP_COUNT
        dprintf (5555, ("h%d uoh alloc before GC", heap_number));
#endif //MULTIPLE_HEAPS
        add_saved_spinlock_info (loh_p, me_release, take_state, msl_status);
        leave_spin_lock (msl);
    }
#endif //BACKGROUND_GC

#ifdef MULTIPLE_HEAPS
    if (!loh_p)
    {
        add_saved_spinlock_info (loh_p, me_release, take_state, msl_status);
        leave_spin_lock (msl);
    }
#endif //MULTIPLE_HEAPS

    vm_heap->GarbageCollectGeneration (gen_number, gr);

#ifdef MULTIPLE_HEAPS
    if (!loh_p)
    {
        msl_status = enter_spin_lock_msl (msl);
        add_saved_spinlock_info (loh_p, me_acquire, take_state, msl_status);
    }
#endif //MULTIPLE_HEAPS

#ifdef BACKGROUND_GC
    if (loh_p)
    {
        msl_status = enter_spin_lock_msl (msl);
        add_saved_spinlock_info (loh_p, me_acquire, take_state, msl_status);
    }
#endif //BACKGROUND_GC

    return msl_status;
}

inline
bool gc_heap::update_alloc_info (int gen_number, size_t allocated_size, size_t* etw_allocation_amount)
{
    bool exceeded_p = false;
    int oh_index = gen_to_oh (gen_number);
    allocated_since_last_gc[oh_index] += allocated_size;

    size_t& etw_allocated = etw_allocation_running_amount[oh_index];
    etw_allocated += allocated_size;
    if (etw_allocated > etw_allocation_tick)
    {
        *etw_allocation_amount = etw_allocated;
        exceeded_p = true;
        etw_allocated = 0;
    }

    return exceeded_p;
}

allocation_state gc_heap::try_allocate_more_space (alloc_context* acontext, size_t size,
                                    uint32_t flags, int gen_number)
{
    enter_msl_status msl_status = msl_entered;

    if (gc_heap::gc_started)
    {
        wait_for_gc_done();
        //dprintf (5555, ("h%d TAMS g%d %zd returning a_state_retry_allocate!", heap_number, gen_number, size));

        return a_state_retry_allocate;
    }

    bool loh_p = (gen_number > 0);
    GCSpinLock* msl = loh_p ? &more_space_lock_uoh : &more_space_lock_soh;

#ifdef SYNCHRONIZATION_STATS
    int64_t msl_acquire_start = minipal_hires_ticks();
#endif //SYNCHRONIZATION_STATS

    msl_status = enter_spin_lock_msl (msl);
    check_msl_status ("TAMS", size);
    //if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;
    add_saved_spinlock_info (loh_p, me_acquire, mt_try_alloc, msl_status);
    dprintf (SPINLOCK_LOG, ("[%d]Emsl for alloc", heap_number));
#ifdef SYNCHRONIZATION_STATS
    int64_t msl_acquire = minipal_hires_ticks() - msl_acquire_start;
    total_msl_acquire += msl_acquire;
    num_msl_acquired++;
    if (msl_acquire > 200)
    {
        num_high_msl_acquire++;
    }
    else
    {
        num_low_msl_acquire++;
    }
#endif //SYNCHRONIZATION_STATS

    dprintf (3, ("requested to allocate %zd bytes on gen%d", size, gen_number));

    int align_const = get_alignment_constant (gen_number <= max_generation);

    // Full-GC notification: keep the stock check ahead of the arena branch,
    // with the same lock held. An allocation the arena serves returns from that
    // branch, so a check after it would never run for a thread that allocates
    // mostly inside scopes; the approach then comes a collection later.
    // P2/P3: the check is the stock one, it only reads budgets and may set the
    // approach event, and with no scope open the branch it now precedes does
    // nothing, so the order of the rest is unchanged.
    if (fgn_maxgen_percent)
    {
        check_for_full_gc (gen_number, size);
    }

#ifdef ARENA_SCOPES
    // With the feature off this is one predictable branch on a value written
    // once at GC initialization (arena_enabled_p), before the per-context tag
    // test, so a stock gen0 slow path pays no arena work (STRIP-NOTES (b) 1).
    if ((gen_number == 0) && arena_safe_p && (arena_of (acontext) != nullptr))
    {
        arena_state* arena = arena_of (acontext);
        // What this thread's scopes allocated in first quanta handed out at
        // enter joins this heap's allocation figures here, under the lock; the
        // allocation that follows reports them (update_alloc_info, the
        // allocation tick). A first quantum this allocation outgrows counts
        // whole, as a quantum handed out here would.
        if ((arena->enter_quantum_start != nullptr) && (arena->state == arena_active) && !arena->diverting)
        {
            arena->tick_pending += arena->enter_quantum_bytes;
            arena->enter_quantum_start = nullptr;
        }
        if (arena->tick_pending != 0)
        {
            arena_report_tick_pending (arena);
        }
#ifdef MULTIPLE_HEAPS
        if ((arena->state == arena_active) && !arena->diverting && (arena->heap != this))
        {
            // allocate_more_space sends an active scope to its arena's heap;
            // the arena was re-homed while this thread waited for the lock.
            leave_spin_lock (msl);
            return a_state_retry_allocate;
        }
#endif //MULTIPLE_HEAPS
        if ((arena->state == arena_active) && !arena->diverting)
        {
            arena_count (arena_cnt_slow_path_allocs, 1);
        }
        if ((arena->state == arena_active) && !arena->diverting &&
            arena_try_allocate (arena, acontext, size, flags, align_const))
        {
            // arena_try_allocate released more_space_lock_soh.
            return a_state_can_allocate;
        }
    }
#endif //ARENA_SCOPES

#ifdef BGC_SERVO_TUNING
    if ((gen_number != 0) && bgc_tuning::should_trigger_bgc_loh())
    {
        msl_status = trigger_gc_for_alloc (max_generation, reason_bgc_tuning_loh, msl, loh_p, mt_try_servo_budget);
        if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;
    }
    else
#endif //BGC_SERVO_TUNING
    {
        bool trigger_on_budget_loh_p =
#ifdef BGC_SERVO_TUNING
            !bgc_tuning::enable_fl_tuning;
#else
            true;
#endif //BGC_SERVO_TUNING

        bool check_budget_p = true;
        if (gen_number != 0)
        {
            check_budget_p = trigger_on_budget_loh_p;
        }

        if (check_budget_p && !(new_allocation_allowed (gen_number)))
        {
            if (fgn_maxgen_percent && (gen_number == 0))
            {
                // We only check gen0 every so often, so take this opportunity to check again.
                check_for_full_gc (gen_number, size);
            }

#ifdef BACKGROUND_GC
            bool recheck_p = wait_for_bgc_high_memory (awr_gen0_alloc, loh_p, &msl_status);
            if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;
#endif //BACKGROUND_GC

#ifdef SYNCHRONIZATION_STATS
            bad_suspension++;
#endif //SYNCHRONIZATION_STATS
            dprintf (2, ("h%d running out of budget on gen%d, gc", heap_number, gen_number));

#ifdef BACKGROUND_GC
            bool trigger_gc_p = true;
            if (recheck_p)
                trigger_gc_p = !(new_allocation_allowed (gen_number));

            if (trigger_gc_p)
#endif //BACKGROUND_GC
            {
                if (!settings.concurrent || (gen_number == 0))
                {
                    msl_status = trigger_gc_for_alloc (0, ((gen_number == 0) ? reason_alloc_soh : reason_alloc_loh),
                                                       msl, loh_p, mt_try_budget);
                    if (msl_status == msl_retry_different_heap) return a_state_retry_allocate;
                }
            }
        }
    }

    allocation_state can_allocate = ((gen_number == 0) ?
        allocate_soh (gen_number, size, acontext, flags, align_const) :
        allocate_uoh (gen_number, size, acontext, flags, align_const));

    return can_allocate;
}

#ifdef MULTIPLE_HEAPS
void gc_heap::balance_heaps (alloc_context* acontext)
{
    if (acontext->get_alloc_count() < 4)
    {
        if (acontext->get_alloc_count() == 0)
        {
            int home_hp_num = heap_select::select_heap (acontext);
            acontext->set_home_heap (GCHeap::GetHeap (home_hp_num));
            gc_heap* hp = acontext->get_home_heap ()->pGenGCHeap;
            acontext->set_alloc_heap (acontext->get_home_heap ());
            hp->alloc_context_count = hp->alloc_context_count + 1;

#ifdef HEAP_BALANCE_INSTRUMENTATION
            uint16_t ideal_proc_no = 0;
            GCToOSInterface::GetCurrentThreadIdealProc (&ideal_proc_no);

            uint32_t proc_no = GCToOSInterface::GetCurrentProcessorNumber ();

            add_to_hb_numa (proc_no, ideal_proc_no,
                home_hp_num, false, true, false);

            dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMPafter GC: 1st alloc on p%3d, h%d, ip: %d",
                proc_no, home_hp_num, ideal_proc_no));
#endif //HEAP_BALANCE_INSTRUMENTATION
        }
    }
    else
    {
        BOOL set_home_heap = FALSE;
        gc_heap* home_hp = NULL;
        int proc_hp_num = 0;

#ifdef HEAP_BALANCE_INSTRUMENTATION
        bool alloc_count_p = true;
        bool multiple_procs_p = false;
        bool set_ideal_p = false;
        uint32_t proc_no = GCToOSInterface::GetCurrentProcessorNumber ();
        uint32_t last_proc_no = proc_no;
#endif //HEAP_BALANCE_INSTRUMENTATION

        if (heap_select::can_find_heap_fast ())
        {
            assert (acontext->get_home_heap () != NULL);
            home_hp = acontext->get_home_heap ()->pGenGCHeap;
            proc_hp_num = heap_select::select_heap (acontext);

            if (home_hp != gc_heap::g_heaps[proc_hp_num])
            {
#ifdef HEAP_BALANCE_INSTRUMENTATION
                alloc_count_p = false;
#endif //HEAP_BALANCE_INSTRUMENTATION
                set_home_heap = TRUE;
            }
            else if ((acontext->get_alloc_count() & 15) == 0)
                set_home_heap = TRUE;
        }
        else
        {
            if ((acontext->get_alloc_count() & 3) == 0)
                set_home_heap = TRUE;
        }

        if (set_home_heap)
        {
            /*
                        // Since we are balancing up to MAX_SUPPORTED_HEAPS, no need for this.
                        if (n_heaps > MAX_SUPPORTED_HEAPS)
                        {
                            // on machines with many processors cache affinity is really king, so don't even try
                            // to balance on these.
                            acontext->home_heap = GCHeap::GetHeap( heap_select::select_heap(acontext));
                            acontext->alloc_heap = acontext->home_heap;
                        }
                        else
            */
            {
                gc_heap* org_hp = acontext->get_alloc_heap ()->pGenGCHeap;
                int org_hp_num = org_hp->heap_number;
                int final_alloc_hp_num = org_hp_num;

                dynamic_data* dd = org_hp->dynamic_data_of (0);
                ptrdiff_t org_size = dd_new_allocation (dd);
                ptrdiff_t total_size = (ptrdiff_t)dd_desired_allocation (dd);

#ifdef HEAP_BALANCE_INSTRUMENTATION
                dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMP[p%3d] ph h%3d, hh: %3d, ah: %3d (%dmb-%dmb), ac: %5d(%s)",
                    proc_no, proc_hp_num, home_hp->heap_number,
                    org_hp_num, (total_size / 1024 / 1024), (org_size / 1024 / 1024),
                    acontext->get_alloc_count(),
                    ((proc_hp_num == home_hp->heap_number) ? "AC" : "H")));
#endif //HEAP_BALANCE_INSTRUMENTATION

                int org_alloc_context_count;
                int max_alloc_context_count;
                gc_heap* max_hp;
                int max_hp_num = 0;
                ptrdiff_t max_size;
                size_t local_delta = max (((size_t)org_size >> 6), min_gen0_balance_delta);
                size_t delta = local_delta;

                if (((size_t)org_size + 2 * delta) >= (size_t)total_size)
                {
                    acontext->inc_alloc_count();
                    return;
                }

#ifdef HEAP_BALANCE_INSTRUMENTATION
                proc_no = GCToOSInterface::GetCurrentProcessorNumber ();
                if (proc_no != last_proc_no)
                {
                    dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMPSP: %d->%d", last_proc_no, proc_no));
                    multiple_procs_p = true;
                    last_proc_no = proc_no;
                }

                int new_home_hp_num = heap_select::proc_no_to_heap_no[proc_no];
#else
                int new_home_hp_num = heap_select::select_heap(acontext);
#endif //HEAP_BALANCE_INSTRUMENTATION
                gc_heap* new_home_hp = gc_heap::g_heaps[new_home_hp_num];
                acontext->set_home_heap (new_home_hp->vm_heap);

                int start, end, finish;
                heap_select::get_heap_range_for_heap (new_home_hp_num, &start, &end);
                finish = start + n_heaps;

                do
                {
                    max_hp = org_hp;
                    max_hp_num = org_hp_num;
                    max_size = org_size + delta;
                    org_alloc_context_count = org_hp->alloc_context_count;
                    max_alloc_context_count = org_alloc_context_count;
                    if (org_hp == new_home_hp)
                        max_size = max_size + delta;

                    if (max_alloc_context_count > 1)
                        max_size /= max_alloc_context_count;

                    // check if the new home heap has more space
                    if (org_hp != new_home_hp)
                    {
                        dd = new_home_hp->dynamic_data_of(0);
                        ptrdiff_t size = dd_new_allocation(dd);

                        // favor new home heap over org heap
                        size += delta * 2;

                        int new_home_hp_alloc_context_count = new_home_hp->alloc_context_count;
                        if (new_home_hp_alloc_context_count > 0)
                            size /= (new_home_hp_alloc_context_count + 1);

                        if (size > max_size)
                        {
#ifdef HEAP_BALANCE_INSTRUMENTATION
                            dprintf(HEAP_BALANCE_TEMP_LOG, ("TEMPorg h%d(%dmb), m h%d(%dmb)",
                                org_hp_num, (max_size / 1024 / 1024),
                                new_home_hp_num, (size / 1024 / 1024)));
#endif //HEAP_BALANCE_INSTRUMENTATION

                            max_hp = new_home_hp;
                            max_size = size;
                            max_hp_num = new_home_hp_num;
                            max_alloc_context_count = new_home_hp_alloc_context_count;
                        }
                    }

                    // consider heaps both inside our local NUMA node,
                    // and outside, but with different thresholds
                    enum
                    {
                        LOCAL_NUMA_NODE,
                        REMOTE_NUMA_NODE
                    };

                    for (int pass = LOCAL_NUMA_NODE; pass <= REMOTE_NUMA_NODE; pass++)
                    {
                        int count = end - start;
                        int max_tries = min(count, 4);

                        // we will consider max_tries consecutive (in a circular sense)
                        // other heaps from a semi random starting point

                        // alloc_count often increases by multiples of 16 (due to logic at top of routine),
                        // and we want to advance the starting point by 4 between successive calls,
                        // therefore the shift right by 2 bits
                        int heap_num = start + ((acontext->get_alloc_count() >> 2) + new_home_hp_num) % count;

#ifdef HEAP_BALANCE_INSTRUMENTATION
                        dprintf(HEAP_BALANCE_TEMP_LOG, ("TEMP starting at h%d (home_heap_num = %d, alloc_count = %d)", heap_num, new_home_hp_num, acontext->get_alloc_count()));
#endif //HEAP_BALANCE_INSTRUMENTATION

                        for (int tries = max_tries; --tries >= 0; heap_num++)
                        {
                            // wrap around if we hit the end of our range
                            if (heap_num >= end)
                                heap_num -= count;
                            // wrap around if we hit the end of the heap numbers
                            while (heap_num >= n_heaps)
                                heap_num -= n_heaps;

                            assert (heap_num < n_heaps);
                            gc_heap* hp = gc_heap::g_heaps[heap_num];
                            dd = hp->dynamic_data_of(0);
                            ptrdiff_t size = dd_new_allocation(dd);

#ifdef HEAP_BALANCE_INSTRUMENTATION
                            dprintf(HEAP_BALANCE_TEMP_LOG, ("TEMP looking at h%d(%dmb)",
                                heap_num, (size / 1024 / 1024)));
#endif //HEAP_BALANCE_INSTRUMENTATION
                            // if the size is not bigger than what we already have,
                            // give up immediately, as it can't be a winner...
                            // this is a micro-optimization to avoid fetching the
                            // alloc_context_count and possibly dividing by it
                            if (size <= max_size)
                                continue;

                            int hp_alloc_context_count = hp->alloc_context_count;

                            if (hp_alloc_context_count > 0)
                            {
                                size /= (hp_alloc_context_count + 1);
                            }

                            if (size > max_size)
                            {
#ifdef HEAP_BALANCE_INSTRUMENTATION
                                dprintf(HEAP_BALANCE_TEMP_LOG, ("TEMPorg h%d(%dmb), m h%d(%dmb)",
                                    org_hp_num, (max_size / 1024 / 1024),
                                    hp->heap_number, (size / 1024 / 1024)));
#endif //HEAP_BALANCE_INSTRUMENTATION

                                max_hp = hp;
                                max_size = size;
                                max_hp_num = max_hp->heap_number;
                                max_alloc_context_count = hp_alloc_context_count;
                            }
                        }

                        if ((max_hp == org_hp) && (end < finish))
                        {
                            start = end; end = finish;
                            delta = local_delta * 2; // Make it twice as hard to balance to remote nodes on NUMA.
                        }
                        else
                        {
                            // we already found a better heap, or there are no remote NUMA nodes
                            break;
                        }
                    }
                }
                while (org_alloc_context_count != org_hp->alloc_context_count ||
                       max_alloc_context_count != max_hp->alloc_context_count);

#ifdef HEAP_BALANCE_INSTRUMENTATION
                uint16_t ideal_proc_no_before_set_ideal = 0;
                GCToOSInterface::GetCurrentThreadIdealProc (&ideal_proc_no_before_set_ideal);
#endif //HEAP_BALANCE_INSTRUMENTATION

                if (max_hp != org_hp)
                {
                    final_alloc_hp_num = max_hp->heap_number;

                    // update the alloc_context_count for the original and new heaps.
                    // NOTE: at this time the alloc_context_count for these heaps could have changed due to racing threads,
                    //       but we will update the counts based on what we observed, without trying to re-check or 
                    //       synchronize, as this is just a heuristic to improve our balancing, and doesn't need to 
                    //       be perfectly accurate.
                    org_hp->alloc_context_count = org_hp->alloc_context_count - 1;
                    max_hp->alloc_context_count = max_hp->alloc_context_count + 1;

                    acontext->set_alloc_heap (GCHeap::GetHeap (final_alloc_hp_num));
                    if (!gc_thread_no_affinitize_p)
                    {
                        uint16_t src_proc_no = heap_select::find_proc_no_from_heap_no (org_hp->heap_number);
                        uint16_t dst_proc_no = heap_select::find_proc_no_from_heap_no (max_hp->heap_number);

                        dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMPSW! h%d(p%d)->h%d(p%d)",
                            org_hp_num, src_proc_no, final_alloc_hp_num, dst_proc_no));

#ifdef HEAP_BALANCE_INSTRUMENTATION
                        int current_proc_no_before_set_ideal = GCToOSInterface::GetCurrentProcessorNumber ();
                        if ((uint16_t)current_proc_no_before_set_ideal != last_proc_no)
                        {
                            dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMPSPa: %d->%d", last_proc_no, current_proc_no_before_set_ideal));
                            multiple_procs_p = true;
                        }
#endif //HEAP_BALANCE_INSTRUMENTATION

                        if (!GCToOSInterface::SetCurrentThreadIdealAffinity (src_proc_no, dst_proc_no))
                        {
                            dprintf (HEAP_BALANCE_TEMP_LOG, ("TEMPFailed to set the ideal processor for heap %d %d->%d",
                                org_hp->heap_number, (int)src_proc_no, (int)dst_proc_no));
                        }
#ifdef HEAP_BALANCE_INSTRUMENTATION
                        else
                        {
                            set_ideal_p = true;
                        }
#endif //HEAP_BALANCE_INSTRUMENTATION
                    }
                }

#ifdef HEAP_BALANCE_INSTRUMENTATION
                add_to_hb_numa (proc_no, ideal_proc_no_before_set_ideal,
                    final_alloc_hp_num, multiple_procs_p, alloc_count_p, set_ideal_p);
#endif //HEAP_BALANCE_INSTRUMENTATION
            }
        }
    }
    acontext->inc_alloc_count();
}

ptrdiff_t gc_heap::get_balance_heaps_uoh_effective_budget (int generation_num)
{
#ifndef USE_REGIONS
    if (heap_hard_limit)
    {
        const ptrdiff_t free_list_space = generation_free_list_space (generation_of (generation_num));
        heap_segment* seg = generation_start_segment (generation_of (generation_num));
        assert (heap_segment_next (seg) == nullptr);
        const ptrdiff_t allocated = heap_segment_allocated (seg) - seg->mem;
        // We could calculate the actual end_of_seg_space by taking reserved - allocated,
        // but all heaps have the same reserved memory and this value is only used for comparison.
        return free_list_space - allocated;
    }
    else
#endif // !USE_REGIONS
    {
        return dd_new_allocation (dynamic_data_of (generation_num));
    }
}

gc_heap* gc_heap::balance_heaps_uoh (alloc_context* acontext, size_t alloc_size, int generation_num)
{
    const int home_hp_num = heap_select::select_heap(acontext);
    dprintf (3, ("[h%d] LA: %zd", home_hp_num, alloc_size));
    gc_heap* home_hp = GCHeap::GetHeap(home_hp_num)->pGenGCHeap;
    dynamic_data* dd = home_hp->dynamic_data_of (generation_num);
    const ptrdiff_t home_hp_size = home_hp->get_balance_heaps_uoh_effective_budget (generation_num);

    size_t delta = dd_min_size (dd) / 2;
    int start, end;
    heap_select::get_heap_range_for_heap(home_hp_num, &start, &end);
    const int finish = start + n_heaps;

try_again:
    gc_heap* max_hp = home_hp;
    ptrdiff_t max_size = home_hp_size + delta;

    dprintf (3, ("home hp: %d, max size: %zd",
        home_hp_num,
        max_size));

    for (int i = start; i < end; i++)
    {
        gc_heap* hp = GCHeap::GetHeap(i%n_heaps)->pGenGCHeap;
        const ptrdiff_t size = hp->get_balance_heaps_uoh_effective_budget (generation_num);

        dprintf (3, ("hp: %d, size: %zd", hp->heap_number, size));
        if (size > max_size)
        {
            max_hp = hp;
            max_size = size;
            dprintf (3, ("max hp: %d, max size: %zd",
                max_hp->heap_number,
                max_size));
        }
    }

    if ((max_hp == home_hp) && (end < finish))
    {
        start = end; end = finish;
        delta = dd_min_size (dd) * 3 / 2; // Make it harder to balance to remote nodes on NUMA.
        goto try_again;
    }

    if (max_hp != home_hp)
    {
        dprintf (3, ("uoh: %d(%zd)->%d(%zd)",
            home_hp->heap_number, dd_new_allocation (home_hp->dynamic_data_of (generation_num)),
            max_hp->heap_number, dd_new_allocation (max_hp->dynamic_data_of (generation_num))));
    }

    return max_hp;
}

gc_heap* gc_heap::balance_heaps_uoh_hard_limit_retry (alloc_context* acontext, size_t alloc_size, int generation_num)
{
    assert (heap_hard_limit);
#ifdef USE_REGIONS
    return balance_heaps_uoh (acontext, alloc_size, generation_num);
#else //USE_REGIONS
    const int home_heap = heap_select::select_heap(acontext);
    dprintf (3, ("[h%d] balance_heaps_loh_hard_limit_retry alloc_size: %zd", home_heap, alloc_size));
    int start, end;
    heap_select::get_heap_range_for_heap (home_heap, &start, &end);
    const int finish = start + n_heaps;

    gc_heap* max_hp = nullptr;
    size_t max_end_of_seg_space = alloc_size; // Must be more than this much, or return NULL

try_again:
    {
        for (int i = start; i < end; i++)
        {
            gc_heap* hp = GCHeap::GetHeap (i%n_heaps)->pGenGCHeap;
            heap_segment* seg = generation_start_segment (hp->generation_of (generation_num));
            // With a hard limit, there is only one segment.
            assert (heap_segment_next (seg) == nullptr);
            const size_t end_of_seg_space = heap_segment_reserved (seg) - heap_segment_allocated (seg);
            if (end_of_seg_space >= max_end_of_seg_space)
            {
                dprintf (3, ("Switching heaps in hard_limit_retry! To: [h%d], New end_of_seg_space: %zd", hp->heap_number, end_of_seg_space));
                max_end_of_seg_space = end_of_seg_space;
                max_hp = hp;
            }
        }
    }

    // Only switch to a remote NUMA node if we didn't find space on this one.
    if ((max_hp == nullptr) && (end < finish))
    {
        start = end; end = finish;
        goto try_again;
    }

    return max_hp;
#endif //USE_REGIONS
}

#endif //MULTIPLE_HEAPS

BOOL gc_heap::allocate_more_space(alloc_context* acontext, size_t size,
                                   uint32_t flags, int alloc_generation_number)
{
    allocation_state status = a_state_start;
    int retry_count = 0;
#if defined(ARENA_CHECKER) && defined(MULTIPLE_HEAPS)
    // The last attempt ran into an oracle suspension (see below).
    bool retry_after_verify_p = false;
#endif //ARENA_CHECKER && MULTIPLE_HEAPS

    gc_heap* saved_alloc_heap = 0;

    do
    {
#ifdef MULTIPLE_HEAPS
        if (alloc_generation_number == 0)
        {
#ifdef ARENA_SCOPES
            // An active scope allocates from its arena's heap only (its regions
            // belong to that heap), so it is never balanced to another heap.
            // The init-only flag is the first test, so with the feature off a
            // stock allocation pays one predictable branch and no context
            // load (STRIP-NOTES (b) 2).
            if (arena_safe_p)
            {
                arena_state* arena = arena_of (acontext);
                if ((arena != nullptr) && (arena->state == arena_active) && !arena->diverting)
                {
                    status = arena->heap->try_allocate_more_space (acontext, size, flags, alloc_generation_number);
                    continue;
                }
            }
#endif //ARENA_SCOPES
            balance_heaps (acontext);
            status = acontext->get_alloc_heap ()->pGenGCHeap->try_allocate_more_space (acontext, size, flags, alloc_generation_number);
        }
        else
        {
            uint64_t start_us = GetHighPrecisionTimeStamp ();

            gc_heap* alloc_heap;
            if (heap_hard_limit && (status == a_state_retry_allocate))
            {
                alloc_heap = balance_heaps_uoh_hard_limit_retry (acontext, size, alloc_generation_number);
                bool counted_p = true;
#if defined(ARENA_CHECKER) && defined(MULTIPLE_HEAPS)
                // A retry because the attempt met an oracle suspension
                // (arena_verify_suspend sets gc_started, and the attempt
                // waited it out) is not a heap refusing the allocation; with
                // the oracle checking every close, three in a row are common,
                // and the cap would return null with nothing near the limit.
                // Each such retry needs another suspension to have happened,
                // so the loop still makes progress. Never true without the
                // oracle, which only Checked and Debug builds have.
                counted_p = !retry_after_verify_p;
#endif //ARENA_CHECKER && MULTIPLE_HEAPS
                if (alloc_heap == nullptr || (counted_p && (retry_count++ == UOH_ALLOCATION_RETRY_MAX_COUNT)))
                {
                    return false;
                }
            }
            else
            {
                alloc_heap = balance_heaps_uoh (acontext, size, alloc_generation_number);
                dprintf (3, ("uoh alloc %zd on h%d", size, alloc_heap->heap_number));
                saved_alloc_heap = alloc_heap;
            }

            bool alloced_on_retry = (status == a_state_retry_allocate);

#if defined(ARENA_CHECKER) && defined(MULTIPLE_HEAPS)
            uint64_t verify_suspensions = VolatileLoad (&arena_verify_suspensions);
#endif //ARENA_CHECKER && MULTIPLE_HEAPS
            status = alloc_heap->try_allocate_more_space (acontext, size, flags, alloc_generation_number);
#if defined(ARENA_CHECKER) && defined(MULTIPLE_HEAPS)
            retry_after_verify_p = (VolatileLoad (&arena_verify_suspensions) != verify_suspensions);
#endif //ARENA_CHECKER && MULTIPLE_HEAPS
            dprintf (3, ("UOH h%d %zd returned from TAMS, s %d", alloc_heap->heap_number, size, status));

            uint64_t end_us = GetHighPrecisionTimeStamp ();

            if (status == a_state_retry_allocate)
            {
                // This records that we had to retry due to decommissioned heaps or GC in progress
                dprintf (5555, ("UOH h%d alloc %zd retry!", alloc_heap->heap_number, size));
            }
            else
            {
                if (alloced_on_retry)
                {
                    dprintf (5555, ("UOH h%d allocated %zd on retry (%" PRIu64 "us)", alloc_heap->heap_number, size, (end_us - start_us)));
                }
            }
        }
#else
        status = try_allocate_more_space (acontext, size, flags, alloc_generation_number);
#endif //MULTIPLE_HEAPS
    }
    while (status == a_state_retry_allocate);

    return (status == a_state_can_allocate);
}

void  gc_heap::leave_allocation_segment (generation* gen)
{
    adjust_limit (0, 0, gen);
}

void gc_heap::init_free_and_plug()
{
#ifdef FREE_USAGE_STATS
    int i = (settings.concurrent ? max_generation : 0);

    for (; i <= settings.condemned_generation; i++)
    {
        generation* gen = generation_of (i);
#ifdef DOUBLY_LINKED_FL
        print_free_and_plug ("BGC");
#else
        memset (gen->gen_free_spaces, 0, sizeof (gen->gen_free_spaces));
#endif //DOUBLY_LINKED_FL
        memset (gen->gen_plugs, 0, sizeof (gen->gen_plugs));
        memset (gen->gen_current_pinned_free_spaces, 0, sizeof (gen->gen_current_pinned_free_spaces));
    }

    if (settings.condemned_generation != max_generation)
    {
        for (int i = (settings.condemned_generation + 1); i <= max_generation; i++)
        {
            generation* gen = generation_of (i);
            memset (gen->gen_plugs, 0, sizeof (gen->gen_plugs));
        }
    }
#endif //FREE_USAGE_STATS
}

void gc_heap::print_free_and_plug (const char* msg)
{
#ifdef FREE_USAGE_STATS
    int older_gen = ((settings.condemned_generation == max_generation) ? max_generation : (settings.condemned_generation + 1));
    for (int i = 0; i <= older_gen; i++)
    {
        generation* gen = generation_of (i);
        for (int j = 0; j < NUM_GEN_POWER2; j++)
        {
            if ((gen->gen_free_spaces[j] != 0) || (gen->gen_plugs[j] != 0))
            {
                dprintf (2, ("[%s][h%d][%s#%d]gen%d: 2^%d: F: %zd, P: %zd",
                    msg,
                    heap_number,
                    (settings.concurrent ? "BGC" : "GC"),
                    settings.gc_index,
                    i,
                    (j + 9), gen->gen_free_spaces[j], gen->gen_plugs[j]));
            }
        }
    }
#else
    UNREFERENCED_PARAMETER(msg);
#endif //FREE_USAGE_STATS
}

// replace with allocator::first_suitable_bucket
int gc_heap::find_bucket (size_t size)
{
    size_t sz = BASE_GEN_SIZE;
    int i = 0;

    for (; i < (NUM_GEN_POWER2 - 1); i++)
    {
        if (size < sz)
        {
            break;
        }
        sz = sz * 2;
    }

    return i;
}

void gc_heap::add_gen_plug (int gen_number, size_t plug_size)
{
#ifdef FREE_USAGE_STATS
    dprintf (3, ("adding plug size %zd to gen%d", plug_size, gen_number));
    generation* gen = generation_of (gen_number);
    size_t sz = BASE_GEN_SIZE;
    int i = find_bucket (plug_size);

    (gen->gen_plugs[i])++;
#else
    UNREFERENCED_PARAMETER(gen_number);
    UNREFERENCED_PARAMETER(plug_size);
#endif //FREE_USAGE_STATS
}

void gc_heap::add_item_to_current_pinned_free (int gen_number, size_t free_size)
{
#ifdef FREE_USAGE_STATS
    generation* gen = generation_of (gen_number);
    size_t sz = BASE_GEN_SIZE;
    int i = find_bucket (free_size);

    (gen->gen_current_pinned_free_spaces[i])++;
    generation_pinned_free_obj_space (gen) += free_size;
    dprintf (3, ("left pin free %zd(2^%d) to gen%d, total %zd bytes (%zd)",
        free_size, (i + 10), gen_number,
        generation_pinned_free_obj_space (gen),
        gen->gen_current_pinned_free_spaces[i]));
#else
    UNREFERENCED_PARAMETER(gen_number);
    UNREFERENCED_PARAMETER(free_size);
#endif //FREE_USAGE_STATS
}

// This is only for items large enough to be on the FL
// Ideally we should keep track of smaller ones too but for now
// it's easier to make the accounting right
void gc_heap::add_gen_free (int gen_number, size_t free_size)
{
#ifdef FREE_USAGE_STATS
    dprintf (3, ("adding free size %zd to gen%d", free_size, gen_number));
    if (free_size < min_free_list)
        return;

    generation* gen = generation_of (gen_number);
    size_t sz = BASE_GEN_SIZE;
    int i = find_bucket (free_size);

    (gen->gen_free_spaces[i])++;
    if (gen_number == max_generation)
    {
        dprintf (3, ("Mb b%d: f+ %zd (%zd)",
            i, free_size, gen->gen_free_spaces[i]));
    }
#else
    UNREFERENCED_PARAMETER(gen_number);
    UNREFERENCED_PARAMETER(free_size);
#endif //FREE_USAGE_STATS
}

void gc_heap::remove_gen_free (int gen_number, size_t free_size)
{
#ifdef FREE_USAGE_STATS
    dprintf (3, ("removing free %zd from gen%d", free_size, gen_number));
    if (free_size < min_free_list)
        return;

    generation* gen = generation_of (gen_number);
    size_t sz = BASE_GEN_SIZE;
    int i = find_bucket (free_size);

    (gen->gen_free_spaces[i])--;
    if (gen_number == max_generation)
    {
        dprintf (3, ("Mb b%d: f- %zd (%zd)",
            i, free_size, gen->gen_free_spaces[i]));
    }
#else
    UNREFERENCED_PARAMETER(gen_number);
    UNREFERENCED_PARAMETER(free_size);
#endif //FREE_USAGE_STATS
}

#ifdef DOUBLY_LINKED_FL
// This is only called on free spaces.
BOOL gc_heap::should_set_bgc_mark_bit (uint8_t* o)
{
    if (!current_sweep_seg)
    {
        assert (current_bgc_state == bgc_not_in_process);
        return FALSE;
    }

    // This is cheaper so I am doing this comparison first before having to get the seg for o.
    if (in_range_for_segment (o, current_sweep_seg))
    {
        // The current sweep seg could have free spaces beyond its background_allocated so we need
        // to check for that.
        if ((o >= current_sweep_pos) && (o < heap_segment_background_allocated (current_sweep_seg)))
        {
#ifndef USE_REGIONS
            if (current_sweep_seg == saved_sweep_ephemeral_seg)
            {
                return (o < saved_sweep_ephemeral_start);
            }
            else
#endif //!USE_REGIONS
            {
                return TRUE;
            }
        }
        else
            return FALSE;
    }
    else
    {
        // We can have segments outside the BGC range that were allocated during mark - and we
        // wouldn't have committed the mark array for them and their background_allocated would be
        // non-zero. Don't set mark bits for those.
        // The ones allocated during BGC sweep would have their background_allocated as 0.
        if ((o >= background_saved_lowest_address) && (o < background_saved_highest_address))
        {
            heap_segment* seg = seg_mapping_table_segment_of (o);
            // if bgc_allocated is 0 it means it was allocated during bgc sweep,
            // and everything on it should be considered live.
            uint8_t* background_allocated = heap_segment_background_allocated (seg);
            if (background_allocated == 0)
                return FALSE;
            // During BGC sweep gen1 GCs could add some free spaces in gen2.
            // If we use those, we should not set the mark bits on them.
            // They could either be a newly allocated seg which is covered by the
            // above case; or they are on a seg that's seen but beyond what BGC mark
            // saw.
            else if (o >= background_allocated)
                return FALSE;
            else
                return (!heap_segment_swept_p (seg));
        }
        else
            return FALSE;
    }
}

#endif //DOUBLY_LINKED_FL

uint8_t* gc_heap::allocate_in_older_generation (generation* gen, size_t size,
                                                int from_gen_number,
                                                uint8_t* old_loc REQD_ALIGN_AND_OFFSET_DCL)
{
    size = Align (size);
    assert (size >= Align (min_obj_size));
    assert (from_gen_number < max_generation);
    assert (from_gen_number >= 0);
    assert (generation_of (from_gen_number + 1) == gen);

#ifdef DOUBLY_LINKED_FL
    BOOL consider_bgc_mark_p        = FALSE;
    BOOL check_current_sweep_p      = FALSE;
    BOOL check_saved_sweep_p        = FALSE;
    BOOL try_added_list_p       = (gen->gen_num == max_generation);
    BOOL record_free_list_allocated_p = ((gen->gen_num == max_generation) &&
                                         (current_c_gc_state == c_gc_state_planning));
#endif //DOUBLY_LINKED_FL

    allocator* gen_allocator = generation_allocator (gen);
    BOOL discard_p = gen_allocator->discard_if_no_fit_p ();
#ifdef SHORT_PLUGS
    int pad_in_front = ((old_loc != 0) && ((from_gen_number+1) != max_generation)) ? USE_PADDING_FRONT : 0;
#else //SHORT_PLUGS
    int pad_in_front = 0;
#endif //SHORT_PLUGS

    size_t real_size = size + Align (min_obj_size);
    if (pad_in_front)
        real_size += Align (min_obj_size);

#ifdef RESPECT_LARGE_ALIGNMENT
    real_size += switch_alignment_size (pad_in_front);
#endif //RESPECT_LARGE_ALIGNMENT

    if (! (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, generation_allocation_pointer (gen),
                       generation_allocation_limit (gen), old_loc, USE_PADDING_TAIL | pad_in_front)))
    {
        for (unsigned int a_l_idx = gen_allocator->first_suitable_bucket(real_size * 2);
             a_l_idx < gen_allocator->number_of_buckets(); a_l_idx++)
        {
            uint8_t* free_list = 0;
            uint8_t* prev_free_item = 0;

            BOOL use_undo_p = !discard_p;

#ifdef DOUBLY_LINKED_FL
            if (a_l_idx == 0)
            {
                use_undo_p = FALSE;
            }

            if (try_added_list_p)
            {
                free_list = gen_allocator->added_alloc_list_head_of (a_l_idx);
                while (free_list != 0)
                {
                    dprintf (3, ("considering free list in added list%zx", (size_t)free_list));

                    size_t free_list_size = unused_array_size (free_list);

                    if (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, free_list, (free_list + free_list_size),
                                    old_loc, USE_PADDING_TAIL | pad_in_front))
                    {
                        dprintf (4, ("F:%zx-%zd",
                                    (size_t)free_list, free_list_size));

                        gen_allocator->unlink_item_no_undo_added (a_l_idx, free_list, prev_free_item);
                        generation_free_list_space (gen) -= free_list_size;
                        assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);

                        remove_gen_free (gen->gen_num, free_list_size);

                        if (record_free_list_allocated_p)
                        {
                            generation_set_bgc_mark_bit_p (gen) = should_set_bgc_mark_bit (free_list);
                            dprintf (3333, ("SFA: %p->%p(%d)", free_list, (free_list + free_list_size),
                                (generation_set_bgc_mark_bit_p (gen) ? 1 : 0)));
                        }
                        adjust_limit (free_list, free_list_size, gen);
                        generation_allocate_end_seg_p (gen) = FALSE;

                        goto finished;
                    }
                    // We do first fit on bucket 0 because we are not guaranteed to find a fit there.
                    else if (a_l_idx == 0)
                    {
                        dprintf (3, ("couldn't use this free area, discarding"));
                        generation_free_obj_space (gen) += free_list_size;

                        gen_allocator->unlink_item_no_undo_added (a_l_idx, free_list, prev_free_item);
                        generation_free_list_space (gen) -= free_list_size;
                        assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);

                        remove_gen_free (gen->gen_num, free_list_size);
                    }
                    else
                    {
                        prev_free_item = free_list;
                    }
                    free_list = free_list_slot (free_list);
                }
            }
#endif //DOUBLY_LINKED_FL

            free_list = gen_allocator->alloc_list_head_of (a_l_idx);
            prev_free_item = 0;

            while (free_list != 0)
            {
                dprintf (3, ("considering free list %zx", (size_t)free_list));

                size_t free_list_size = unused_array_size (free_list);

                if (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, free_list, (free_list + free_list_size),
                                old_loc, USE_PADDING_TAIL | pad_in_front))
                {
                    dprintf (4, ("F:%zx-%zd",
                                    (size_t)free_list, free_list_size));

                    gen_allocator->unlink_item (a_l_idx, free_list, prev_free_item, use_undo_p);
                    generation_free_list_space (gen) -= free_list_size;
                    assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);
                    remove_gen_free (gen->gen_num, free_list_size);

#ifdef DOUBLY_LINKED_FL
                    if (!discard_p && !use_undo_p)
                    {
                        gen2_removed_no_undo += free_list_size;
                        dprintf (3, ("h%d: remove with no undo %zd = %zd",
                            heap_number, free_list_size, gen2_removed_no_undo));
                    }

                    if (record_free_list_allocated_p)
                    {
                        generation_set_bgc_mark_bit_p (gen) = should_set_bgc_mark_bit (free_list);
                        dprintf (3333, ("SF: %p(%d)", free_list, (generation_set_bgc_mark_bit_p (gen) ? 1 : 0)));
                    }
#endif //DOUBLY_LINKED_FL

                    adjust_limit (free_list, free_list_size, gen);
                    generation_allocate_end_seg_p (gen) = FALSE;
                    goto finished;
                }
                // We do first fit on bucket 0 because we are not guaranteed to find a fit there.
                else if (discard_p || (a_l_idx == 0))
                {
                    dprintf (3, ("couldn't use this free area, discarding"));
                    generation_free_obj_space (gen) += free_list_size;

                    gen_allocator->unlink_item (a_l_idx, free_list, prev_free_item, FALSE);
                    generation_free_list_space (gen) -= free_list_size;
                    assert ((ptrdiff_t)generation_free_list_space (gen) >= 0);
                    remove_gen_free (gen->gen_num, free_list_size);

#ifdef DOUBLY_LINKED_FL
                    if (!discard_p)
                    {
                        gen2_removed_no_undo += free_list_size;
                        dprintf (3, ("h%d: b0 remove with no undo %zd = %zd",
                            heap_number, free_list_size, gen2_removed_no_undo));
                    }
#endif //DOUBLY_LINKED_FL
                }
                else
                {
                    prev_free_item = free_list;
                }
                free_list = free_list_slot (free_list);
            }
        }
#ifdef USE_REGIONS
        // We don't want to always go back to the first region since there might be many.
        heap_segment* seg = generation_allocation_segment (gen);
        dprintf (3, ("end of seg, starting from alloc seg %p", heap_segment_mem (seg)));
        assert (seg != ephemeral_heap_segment);
        while (true)
#else
        //go back to the beginning of the segment list
        heap_segment* seg = heap_segment_rw (generation_start_segment (gen));
        if (seg != generation_allocation_segment (gen))
        {
            leave_allocation_segment (gen);
            generation_allocation_segment (gen) = seg;
        }
        while (seg != ephemeral_heap_segment)
#endif //USE_REGIONS
        {
            if (size_fit_p(size REQD_ALIGN_AND_OFFSET_ARG, heap_segment_plan_allocated (seg),
                           heap_segment_committed (seg), old_loc, USE_PADDING_TAIL | pad_in_front))
            {
                adjust_limit (heap_segment_plan_allocated (seg),
                              (heap_segment_committed (seg) - heap_segment_plan_allocated (seg)),
                              gen);
                generation_allocate_end_seg_p (gen) = TRUE;
                heap_segment_plan_allocated (seg) =
                    heap_segment_committed (seg);
                dprintf (3, ("seg %p is used for end of seg alloc", heap_segment_mem (seg)));
                goto finished;
            }
            else
            {
                if (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, heap_segment_plan_allocated (seg),
                                heap_segment_reserved (seg), old_loc, USE_PADDING_TAIL | pad_in_front) &&
                    grow_heap_segment (seg, heap_segment_plan_allocated (seg), old_loc, size, pad_in_front REQD_ALIGN_AND_OFFSET_ARG))
                {
                    adjust_limit (heap_segment_plan_allocated (seg),
                                  (heap_segment_committed (seg) - heap_segment_plan_allocated (seg)),
                                  gen);
                    generation_allocate_end_seg_p (gen) = TRUE;
                    heap_segment_plan_allocated (seg) =
                        heap_segment_committed (seg);
                    dprintf (3, ("seg %p is used for end of seg alloc after grow, %p",
                        heap_segment_mem (seg), heap_segment_committed (seg)));

                    goto finished;
                }
                else
                {
                    leave_allocation_segment (gen);
                    heap_segment*   next_seg = heap_segment_next_rw (seg);

#ifdef USE_REGIONS
                    assert (next_seg != ephemeral_heap_segment);
#endif //USE_REGIONS

                    if (next_seg)
                    {
                        generation_allocation_segment (gen) = next_seg;
                        generation_allocation_pointer (gen) = heap_segment_mem (next_seg);
                        generation_allocation_limit (gen) = generation_allocation_pointer (gen);
                        dprintf (3, ("alloc region advanced to %p", heap_segment_mem (next_seg)));
                    }
                    else
                    {
                        size = 0;
                        goto finished;
                    }
                }
            }
            seg = generation_allocation_segment (gen);
        }
        //No need to fix the last region. Will be done later
        size = 0;
        goto finished;
    }

finished:
    if (0 == size)
    {
        return 0;
    }
    else
    {
        uint8_t*  result = generation_allocation_pointer (gen);
        size_t pad = 0;

#ifdef SHORT_PLUGS
        if ((pad_in_front & USE_PADDING_FRONT) &&
            (((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))==0) ||
             ((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))>=DESIRED_PLUG_LENGTH)))
        {
            pad = Align (min_obj_size);
            set_plug_padded (old_loc);
        }
#endif //SHORT_PLUGS

#ifdef FEATURE_STRUCTALIGN
        _ASSERTE(!old_loc || alignmentOffset != 0);
        _ASSERTE(old_loc || requiredAlignment == DATA_ALIGNMENT);
        if (old_loc != 0)
        {
            size_t pad1 = ComputeStructAlignPad(result+pad, requiredAlignment, alignmentOffset);
            set_node_aligninfo (old_loc, requiredAlignment, pad1);
            pad += pad1;
        }
#else // FEATURE_STRUCTALIGN
        if (!((old_loc == 0) || same_large_alignment_p (old_loc, result+pad)))
        {
            pad += switch_alignment_size (pad != 0);
            set_node_realigned (old_loc);
            dprintf (3, ("Allocation realignment old_loc: %zx, new_loc:%zx",
                         (size_t)old_loc, (size_t)(result+pad)));
            assert (same_large_alignment_p (result + pad, old_loc));
        }
#endif // FEATURE_STRUCTALIGN
        dprintf (3, ("Allocate %zd bytes", size));

        if ((old_loc == 0) || (pad != 0))
        {
            //allocating a non plug or a gap, so reset the start region
            generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
        }

        generation_allocation_pointer (gen) += size + pad;
        assert (generation_allocation_pointer (gen) <= generation_allocation_limit (gen));

        generation_free_obj_space (gen) += pad;

        if (generation_allocate_end_seg_p (gen))
        {
            generation_end_seg_allocated (gen) += size;
        }
        else
        {
#ifdef DOUBLY_LINKED_FL
            if (generation_set_bgc_mark_bit_p (gen))
            {
                dprintf (2, ("IOM: %p(->%p(%zd) (%zx-%zx)", old_loc, result, pad,
                        (size_t)(&mark_array [mark_word_of (result)]),
                        (size_t)(mark_array [mark_word_of (result)])));

                set_plug_bgc_mark_bit (old_loc);
            }

            generation_last_free_list_allocated (gen) = old_loc;
#endif //DOUBLY_LINKED_FL

            generation_free_list_allocated (gen) += size;
        }
        generation_allocation_size (gen) += size;

        dprintf (3, ("aio: ptr: %p, limit: %p, sr: %p",
            generation_allocation_pointer (gen), generation_allocation_limit (gen),
            generation_allocation_context_start_region (gen)));

        return (result + pad);
    }
}

#ifndef USE_REGIONS
void gc_heap::repair_allocation_in_expanded_heap (generation* consing_gen)
{
    //make sure that every generation has a planned allocation start
    int  gen_number = max_generation - 1;
    while (gen_number>= 0)
    {
        generation* gen = generation_of (gen_number);
        if (0 == generation_plan_allocation_start (gen))
        {
            realloc_plan_generation_start (gen, consing_gen);

            assert (generation_plan_allocation_start (gen));
        }
        gen_number--;
    }

    // now we know the planned allocation size
    size_t  size = (generation_allocation_limit (consing_gen) - generation_allocation_pointer (consing_gen));
    heap_segment* seg = generation_allocation_segment (consing_gen);
    if (generation_allocation_limit (consing_gen) == heap_segment_plan_allocated (seg))
    {
        if (size != 0)
        {
            heap_segment_plan_allocated (seg) = generation_allocation_pointer (consing_gen);
        }
    }
    else
    {
        assert (settings.condemned_generation == max_generation);
        uint8_t* first_address = generation_allocation_limit (consing_gen);
        //look through the pinned plugs for relevant ones.
        //Look for the right pinned plug to start from.
        size_t mi = 0;
        mark* m = 0;
        while (mi != mark_stack_tos)
        {
            m = pinned_plug_of (mi);
            if ((pinned_plug (m) == first_address))
                break;
            else
                mi++;
        }
        assert (mi != mark_stack_tos);
        pinned_len (m) = size;
    }
}

//tododefrag optimize for new segment (plan_allocated == mem)
uint8_t* gc_heap::allocate_in_expanded_heap (generation* gen,
                                          size_t size,
                                          BOOL& adjacentp,
                                          uint8_t* old_loc,
#ifdef SHORT_PLUGS
                                          BOOL set_padding_on_saved_p,
                                          mark* pinned_plug_entry,
#endif //SHORT_PLUGS
                                          BOOL consider_bestfit,
                                          int active_new_gen_number
                                          REQD_ALIGN_AND_OFFSET_DCL)
{
    dprintf (3, ("aie: P: %p, size: %zx", old_loc, size));

    size = Align (size);
    assert (size >= Align (min_obj_size));
#ifdef SHORT_PLUGS
    int pad_in_front = ((old_loc != 0) && (active_new_gen_number != max_generation)) ? USE_PADDING_FRONT : 0;
#else //SHORT_PLUGS
    int pad_in_front = 0;
#endif //SHORT_PLUGS

    if (consider_bestfit && use_bestfit)
    {
        assert (bestfit_seg);
        dprintf (SEG_REUSE_LOG_1, ("reallocating 0x%p in expanded heap, size: %zd",
                    old_loc, size));
        return bestfit_seg->fit (old_loc,
                                 size REQD_ALIGN_AND_OFFSET_ARG);
    }

    heap_segment* seg = generation_allocation_segment (gen);

    if (! (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, generation_allocation_pointer (gen),
                       generation_allocation_limit (gen), old_loc,
                       ((generation_allocation_limit (gen) !=
                          heap_segment_plan_allocated (seg))? USE_PADDING_TAIL : 0) | pad_in_front)))
    {
        dprintf (3, ("aie: can't fit: ptr: %p, limit: %p", generation_allocation_pointer (gen),
            generation_allocation_limit (gen)));

        adjacentp = FALSE;
        uint8_t* first_address = (generation_allocation_limit (gen) ?
                               generation_allocation_limit (gen) :
                               heap_segment_mem (seg));
        assert (in_range_for_segment (first_address, seg));

        uint8_t* end_address   = heap_segment_reserved (seg);

        dprintf (3, ("aie: first_addr: %p, gen alloc limit: %p, end_address: %p",
            first_address, generation_allocation_limit (gen), end_address));

        size_t mi = 0;
        mark* m = 0;

        if (heap_segment_allocated (seg) != heap_segment_mem (seg))
        {
            assert (settings.condemned_generation == max_generation);
            //look through the pinned plugs for relevant ones.
            //Look for the right pinned plug to start from.
            while (mi != mark_stack_tos)
            {
                m = pinned_plug_of (mi);
                if ((pinned_plug (m) >= first_address) && (pinned_plug (m) < end_address))
                {
                    dprintf (3, ("aie: found pin: %p", pinned_plug (m)));
                    break;
                }
                else
                    mi++;
            }
            if (mi != mark_stack_tos)
            {
                //fix old free list.
                size_t  hsize = (generation_allocation_limit (gen) - generation_allocation_pointer (gen));
                {
                    dprintf(3,("gc filling up hole"));
                    ptrdiff_t mi1 = (ptrdiff_t)mi;
                    while ((mi1 >= 0) &&
                           (pinned_plug (pinned_plug_of(mi1)) != generation_allocation_limit (gen)))
                    {
                        dprintf (3, ("aie: checking pin %p", pinned_plug (pinned_plug_of(mi1))));
                        mi1--;
                    }
                    if (mi1 >= 0)
                    {
                        size_t saved_pinned_len = pinned_len (pinned_plug_of(mi1));
                        pinned_len (pinned_plug_of(mi1)) = hsize;
                        dprintf (3, ("changing %p len %zx->%zx",
                            pinned_plug (pinned_plug_of(mi1)),
                            saved_pinned_len, pinned_len (pinned_plug_of(mi1))));
                    }
                }
            }
        }
        else
        {
            assert (generation_allocation_limit (gen) ==
                    generation_allocation_pointer (gen));
            mi = mark_stack_tos;
        }

        while ((mi != mark_stack_tos) && in_range_for_segment (pinned_plug (m), seg))
        {
            size_t len = pinned_len (m);
            uint8_t*  free_list = (pinned_plug (m) - len);
            dprintf (3, ("aie: testing free item: %p->%p(%zx)",
                free_list, (free_list + len), len));
            if (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, free_list, (free_list + len), old_loc, USE_PADDING_TAIL | pad_in_front))
            {
                dprintf (3, ("aie: Found adequate unused area: %zx, size: %zd",
                            (size_t)free_list, len));
                {
                    generation_allocation_pointer (gen) = free_list;
                    generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
                    generation_allocation_limit (gen) = (free_list + len);
                }
                goto allocate_in_free;
            }
            mi++;
            m = pinned_plug_of (mi);
        }

        //switch to the end of the segment.
        generation_allocation_pointer (gen) = heap_segment_plan_allocated (seg);
        generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
        heap_segment_plan_allocated (seg) = heap_segment_committed (seg);
        generation_allocation_limit (gen) = heap_segment_plan_allocated (seg);
        dprintf (3, ("aie: switching to end of seg: %p->%p(%zx)",
            generation_allocation_pointer (gen), generation_allocation_limit (gen),
            (generation_allocation_limit (gen) - generation_allocation_pointer (gen))));

        if (!size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, generation_allocation_pointer (gen),
                         generation_allocation_limit (gen), old_loc, USE_PADDING_TAIL | pad_in_front))
        {
            dprintf (3, ("aie: ptr: %p, limit: %p, can't alloc", generation_allocation_pointer (gen),
                generation_allocation_limit (gen)));
            assert (!"Can't allocate if no free space");
            return 0;
        }
    }
    else
    {
        adjacentp = TRUE;
    }

allocate_in_free:
    {
        uint8_t*  result = generation_allocation_pointer (gen);
        size_t pad = 0;

#ifdef SHORT_PLUGS
        if ((pad_in_front & USE_PADDING_FRONT) &&
            (((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))==0) ||
             ((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))>=DESIRED_PLUG_LENGTH)))

        {
            pad = Align (min_obj_size);
            set_padding_in_expand (old_loc, set_padding_on_saved_p, pinned_plug_entry);
        }
#endif //SHORT_PLUGS

#ifdef FEATURE_STRUCTALIGN
        _ASSERTE(!old_loc || alignmentOffset != 0);
        _ASSERTE(old_loc || requiredAlignment == DATA_ALIGNMENT);
        if (old_loc != 0)
        {
            size_t pad1 = ComputeStructAlignPad(result+pad, requiredAlignment, alignmentOffset);
            set_node_aligninfo (old_loc, requiredAlignment, pad1);
            pad += pad1;
            adjacentp = FALSE;
        }
#else // FEATURE_STRUCTALIGN
        if (!((old_loc == 0) || same_large_alignment_p (old_loc, result+pad)))
        {
            pad += switch_alignment_size (pad != 0);
            set_node_realigned (old_loc);
            dprintf (3, ("Allocation realignment old_loc: %zx, new_loc:%zx",
                         (size_t)old_loc, (size_t)(result+pad)));
            assert (same_large_alignment_p (result + pad, old_loc));
            adjacentp = FALSE;
        }
#endif // FEATURE_STRUCTALIGN

        if ((old_loc == 0) || (pad != 0))
        {
            //allocating a non plug or a gap, so reset the start region
            generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
        }

        generation_allocation_pointer (gen) += size + pad;
        assert (generation_allocation_pointer (gen) <= generation_allocation_limit (gen));
        dprintf (3, ("Allocated in expanded heap %zx:%zd", (size_t)(result+pad), size));

        dprintf (3, ("aie: ptr: %p, limit: %p, sr: %p",
            generation_allocation_pointer (gen), generation_allocation_limit (gen),
            generation_allocation_context_start_region (gen)));

        return result + pad;
    }
}

generation*  gc_heap::ensure_ephemeral_heap_segment (generation* consing_gen)
{
    heap_segment* seg = generation_allocation_segment (consing_gen);
    if (seg != ephemeral_heap_segment)
    {
        assert (generation_allocation_pointer (consing_gen)>= heap_segment_mem (seg));
        assert (generation_allocation_pointer (consing_gen)<= heap_segment_committed (seg));

        //fix the allocated size of the segment.
        heap_segment_plan_allocated (seg) = generation_allocation_pointer (consing_gen);

        generation* new_consing_gen = generation_of (max_generation - 1);
        generation_allocation_pointer (new_consing_gen) =
                heap_segment_mem (ephemeral_heap_segment);
        generation_allocation_limit (new_consing_gen) =
            generation_allocation_pointer (new_consing_gen);
        generation_allocation_context_start_region (new_consing_gen) =
            generation_allocation_pointer (new_consing_gen);
        generation_allocation_segment (new_consing_gen) = ephemeral_heap_segment;

        return new_consing_gen;
    }
    else
        return consing_gen;
}

#endif //!USE_REGIONS

inline
heap_segment* gc_heap::get_next_alloc_seg (generation* gen)
{
#ifdef USE_REGIONS
    heap_segment* saved_region = generation_allocation_segment (gen);
    int gen_num = heap_segment_gen_num (saved_region);

    heap_segment* region = saved_region;

    while (1)
    {
        region = heap_segment_non_sip (region);

        if (region)
        {
            break;
        }
        else
        {
            if (gen_num > 0)
            {
                gen_num--;
                region = generation_start_segment (generation_of (gen_num));
                dprintf (REGIONS_LOG, ("h%d next alloc region: switching to next gen%d start %zx(%p)",
                    heap_number, heap_segment_gen_num (region), (size_t)region,
                    heap_segment_mem (region)));
            }
            else
            {
                assert (!"ran out regions when getting the next alloc seg!");
            }
        }
    }

    if (region != saved_region)
    {
        dprintf (REGIONS_LOG, ("init allocate region for gen%d to %p(%d)",
            gen->gen_num, heap_segment_mem (region), heap_segment_gen_num (region)));
        init_alloc_info (gen, region);
    }

    return region;
#else
    return generation_allocation_segment (gen);
#endif //USE_REGIONS
}

bool gc_heap::decide_on_gen1_pin_promotion (float pin_frag_ratio, float pin_surv_ratio)
{
    return ((pin_frag_ratio > 0.15) && (pin_surv_ratio > 0.30));
}

// Add the size of the pinned plug to the higher generation's pinned allocations.
void gc_heap::attribute_pin_higher_gen_alloc (
#ifdef USE_REGIONS
                                              heap_segment* seg, int to_gen_number,
#endif
                                              uint8_t* plug, size_t len)
{
    //find out which gen this pinned plug came from
    int frgn = object_gennum (plug);
    if ((frgn != (int)max_generation) && settings.promotion)
    {
        generation_pinned_allocation_sweep_size (generation_of (frgn + 1)) += len;

#ifdef USE_REGIONS
        // With regions it's a bit more complicated since we only set the plan_gen_num
        // of a region after we've planned it. This means if the pinning plug is in
        // the same seg we are planning, we haven't set its plan_gen_num yet. So we
        // need to check for that first.
        int togn = (in_range_for_segment (plug, seg) ? to_gen_number : object_gennum_plan (plug));
#else
        int togn = object_gennum_plan (plug);
#endif //USE_REGIONS
        if (frgn < togn)
        {
            generation_pinned_allocation_compact_size (generation_of (togn)) += len;
        }
    }
}

#ifdef USE_REGIONS
void gc_heap::attribute_pin_higher_gen_alloc (int frgn, int togn, size_t len)
{
    if ((frgn != (int)max_generation) && settings.promotion)
    {
        generation_pinned_allocation_sweep_size (generation_of (frgn + 1)) += len;

        if (frgn < togn)
        {
            generation_pinned_allocation_compact_size (generation_of (togn)) += len;
        }
    }
}
#endif //USE_REGIONS

uint8_t* gc_heap::allocate_in_condemned_generations (generation* gen,
                                                  size_t size,
                                                  int from_gen_number,
#ifdef SHORT_PLUGS
                                                  BOOL* convert_to_pinned_p,
                                                  uint8_t* next_pinned_plug,
                                                  heap_segment* current_seg,
#endif //SHORT_PLUGS
                                                  uint8_t* old_loc
                                                  REQD_ALIGN_AND_OFFSET_DCL)
{
#ifndef USE_REGIONS
    // Make sure that the youngest generation gap hasn't been allocated
    if (settings.promotion)
    {
        assert (generation_plan_allocation_start (youngest_generation) == 0);
    }
#endif //!USE_REGIONS

    size = Align (size);
    assert (size >= Align (min_obj_size));
    int to_gen_number = from_gen_number;
    if (from_gen_number != (int)max_generation)
    {
        to_gen_number = from_gen_number + (settings.promotion ? 1 : 0);
    }

    dprintf (3, ("aic gen%d: s: %zd, ac: %p-%p", gen->gen_num, size,
            generation_allocation_pointer (gen), generation_allocation_limit (gen)));

#ifdef SHORT_PLUGS
    int pad_in_front = ((old_loc != 0) && (to_gen_number != max_generation)) ? USE_PADDING_FRONT : 0;

    // A near-region-sized plug can't fit with front padding even in an empty region, so skip the padding.
    // This is safe because front padding only exists to protect short plugs (shorter than sizeof(plug_and_gap))
    // from being overwritten by the plug_and_gap header during compaction — a plug this large is in no such danger.
    if ((pad_in_front & USE_PADDING_FRONT) &&
        (size + Align (min_obj_size) >
        ((size_t)1 << min_segment_size_shr) - sizeof (aligned_plug_and_gap)))
    {
        pad_in_front = 0;
    }
#else //SHORT_PLUGS
    int pad_in_front = 0;
#endif //SHORT_PLUGS

    if ((from_gen_number != -1) && (from_gen_number != (int)max_generation) && settings.promotion)
    {
        generation_condemned_allocated (generation_of (from_gen_number + (settings.promotion ? 1 : 0))) += size;
        generation_allocation_size (generation_of (from_gen_number + (settings.promotion ? 1 : 0))) += size;
    }
retry:
    {
        heap_segment* seg = get_next_alloc_seg (gen);
#ifdef ARENA_SCOPES
        // The rule of folding (arena_plan_leave_sparse_dest). The flags are
        // false unless a sparse fold marked a region on this heap.
        if ((arena_sparse_fold_p || arena_sparse_gen1_p) &&
            ((seg->flags & heap_segment_flags_arena_sparse) != 0) &&
            (generation_allocation_pointer (gen) == heap_segment_mem (seg)) &&
            arena_plan_leave_sparse_dest (gen, seg, old_loc))
        {
            goto retry;
        }
#endif //ARENA_SCOPES
        if (! (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, generation_allocation_pointer (gen),
                           generation_allocation_limit (gen), old_loc,
                           ((generation_allocation_limit (gen) != heap_segment_plan_allocated (seg))?USE_PADDING_TAIL:0)|pad_in_front)))
        {
            if ((! (pinned_plug_que_empty_p()) &&
                 (generation_allocation_limit (gen) ==
                  pinned_plug (oldest_pin()))))
            {
                size_t entry = deque_pinned_plug();
                mark* pinned_plug_entry = pinned_plug_of (entry);
                size_t len = pinned_len (pinned_plug_entry);
                uint8_t* plug = pinned_plug (pinned_plug_entry);
                set_new_pin_info (pinned_plug_entry, generation_allocation_pointer (gen));

#ifdef USE_REGIONS
                if (to_gen_number == 0)
                {
                    update_planned_gen0_free_space (pinned_len (pinned_plug_entry), plug);
                    dprintf (REGIONS_LOG, ("aic: not promotion, gen0 added free space %zd at %p",
                                    pinned_len (pinned_plug_entry), plug));
                }
#endif //USE_REGIONS

#ifdef FREE_USAGE_STATS
                generation_allocated_in_pinned_free (gen) += generation_allocated_since_last_pin (gen);
                dprintf (3, ("allocated %zd so far within pin %zx, total->%zd",
                    generation_allocated_since_last_pin (gen),
                    plug,
                    generation_allocated_in_pinned_free (gen)));
                generation_allocated_since_last_pin (gen) = 0;

                add_item_to_current_pinned_free (gen->gen_num, pinned_len (pinned_plug_of (entry)));
#endif //FREE_USAGE_STATS

                dprintf (3, ("mark stack bos: %zd, tos: %zd, aic: p %p len: %zx->%zx",
                    mark_stack_bos, mark_stack_tos, plug, len, pinned_len (pinned_plug_of (entry))));

                assert(mark_stack_array[entry].len == 0 ||
                       mark_stack_array[entry].len >= Align(min_obj_size));
                generation_allocation_pointer (gen) = plug + len;
                generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
                generation_allocation_limit (gen) = heap_segment_plan_allocated (seg);
                set_allocator_next_pin (gen);
                attribute_pin_higher_gen_alloc (
#ifdef USE_REGIONS
                                                seg, to_gen_number,
#endif
                                                plug, len);

                goto retry;
            }

            if (generation_allocation_limit (gen) != heap_segment_plan_allocated (seg))
            {
                generation_allocation_limit (gen) = heap_segment_plan_allocated (seg);
                dprintf (3, ("changed limit to plan alloc: %p", generation_allocation_limit (gen)));
            }
            else
            {
                if (heap_segment_plan_allocated (seg) != heap_segment_committed (seg))
                {
                    heap_segment_plan_allocated (seg) = heap_segment_committed (seg);
                    generation_allocation_limit (gen) = heap_segment_plan_allocated (seg);
                    dprintf (3, ("changed limit to commit: %p", generation_allocation_limit (gen)));
                }
                else
                {
#if !defined(RESPECT_LARGE_ALIGNMENT) && !defined(USE_REGIONS)
                    assert (gen != youngest_generation);
#endif //!RESPECT_LARGE_ALIGNMENT && !USE_REGIONS

                    if (size_fit_p (size REQD_ALIGN_AND_OFFSET_ARG, generation_allocation_pointer (gen),
                                    heap_segment_reserved (seg), old_loc, USE_PADDING_TAIL | pad_in_front) &&
                        (grow_heap_segment (seg, generation_allocation_pointer (gen), old_loc,
                                            size, pad_in_front REQD_ALIGN_AND_OFFSET_ARG)))
                    {
                        dprintf (3, ("Expanded segment allocation by committing more memory"));
                        heap_segment_plan_allocated (seg) = heap_segment_committed (seg);
                        generation_allocation_limit (gen) = heap_segment_plan_allocated (seg);
                    }
                    else
                    {
                        heap_segment*   next_seg = heap_segment_next (seg);
                        dprintf (REGIONS_LOG, ("aic next: %p(%p,%p) -> %p(%p,%p)",
                            heap_segment_mem (seg), heap_segment_allocated (seg), heap_segment_plan_allocated (seg),
                            (next_seg ? heap_segment_mem (next_seg) : 0),
                            (next_seg ? heap_segment_allocated (next_seg) : 0),
                            (next_seg ? heap_segment_plan_allocated (next_seg) : 0)));
                        assert (generation_allocation_pointer (gen)>=
                                heap_segment_mem (seg));
                        // Verify that all pinned plugs for this segment are consumed
                        if (!pinned_plug_que_empty_p() &&
                            ((pinned_plug (oldest_pin()) < heap_segment_allocated (seg)) &&
                             (pinned_plug (oldest_pin()) >= generation_allocation_pointer (gen))))
                        {
                            LOG((LF_GC, LL_INFO10, "remaining pinned plug %p while leaving segment on allocation",
                                         pinned_plug (oldest_pin())));
                            FATAL_GC_ERROR();
                        }
                        assert (generation_allocation_pointer (gen)>=
                                heap_segment_mem (seg));
                        assert (generation_allocation_pointer (gen)<=
                                heap_segment_committed (seg));
                        heap_segment_plan_allocated (seg) = generation_allocation_pointer (gen);

#ifdef USE_REGIONS
                        set_region_plan_gen_num (seg, to_gen_number);
                        if ((next_seg == 0) && (heap_segment_gen_num (seg) > 0))
                        {
                            // We need to switch to a younger gen's segments so the allocate seg will be in
                            // sync with the pins.
                            next_seg = generation_start_segment (generation_of (heap_segment_gen_num (seg) - 1));
                            dprintf (REGIONS_LOG, ("h%d aic: switching to next gen%d start %zx(%p)",
                                heap_number, heap_segment_gen_num (next_seg), (size_t)next_seg,
                                heap_segment_mem (next_seg)));
                        }
#endif //USE_REGIONS

                        if (next_seg)
                        {
                            init_alloc_info (gen, next_seg);
                        }
                        else
                        {
#ifdef USE_REGIONS
                            assert (!"should not happen for regions!");
#else
                            return 0; //should only happen during allocation of generation 0 gap
                            // in that case we are going to grow the heap anyway
#endif //USE_REGIONS
                        }
                    }
                }
            }
            set_allocator_next_pin (gen);

            goto retry;
        }
    }

    {
        assert (generation_allocation_pointer (gen)>=
                heap_segment_mem (generation_allocation_segment (gen)));
        uint8_t* result = generation_allocation_pointer (gen);
        size_t pad = 0;
#ifdef SHORT_PLUGS
        if ((pad_in_front & USE_PADDING_FRONT) &&
            (((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))==0) ||
             ((generation_allocation_pointer (gen) - generation_allocation_context_start_region (gen))>=DESIRED_PLUG_LENGTH)))
        {
            ptrdiff_t dist = old_loc - result;
            if (dist == 0)
            {
                dprintf (3, ("old alloc: %p, same as new alloc, not padding", old_loc));
                pad = 0;
            }
            else
            {
                if ((dist > 0) && (dist < (ptrdiff_t)Align (min_obj_size)))
                {
                    dprintf (1, ("old alloc: %p, only %zd bytes > new alloc! Shouldn't happen", old_loc, dist));
                    FATAL_GC_ERROR();
                }

                pad = Align (min_obj_size);
                set_plug_padded (old_loc);
            }
        }
#endif //SHORT_PLUGS
#ifdef FEATURE_STRUCTALIGN
        _ASSERTE(!old_loc || alignmentOffset != 0);
        _ASSERTE(old_loc || requiredAlignment == DATA_ALIGNMENT);
        if ((old_loc != 0))
        {
            size_t pad1 = ComputeStructAlignPad(result+pad, requiredAlignment, alignmentOffset);
            set_node_aligninfo (old_loc, requiredAlignment, pad1);
            pad += pad1;
        }
#else // FEATURE_STRUCTALIGN
        if (!((old_loc == 0) || same_large_alignment_p (old_loc, result+pad)))
        {
            pad += switch_alignment_size (pad != 0);
            set_node_realigned(old_loc);
            dprintf (3, ("Allocation realignment old_loc: %zx, new_loc:%zx",
                         (size_t)old_loc, (size_t)(result+pad)));
            assert (same_large_alignment_p (result + pad, old_loc));
        }
#endif // FEATURE_STRUCTALIGN

#ifdef SHORT_PLUGS
        if ((next_pinned_plug != 0) && (pad != 0) && (generation_allocation_segment (gen) == current_seg))
        {
            assert (old_loc != 0);
            ptrdiff_t dist_to_next_pin = (ptrdiff_t)(next_pinned_plug - (generation_allocation_pointer (gen) + size + pad));
            assert (dist_to_next_pin >= 0);

            if ((dist_to_next_pin >= 0) && (dist_to_next_pin < (ptrdiff_t)Align (min_obj_size)))
            {
                dprintf (3, ("%p->(%p,%p),%p(%zx)(%zx),NP->PP",
                    old_loc,
                    generation_allocation_pointer (gen),
                    generation_allocation_limit (gen),
                    next_pinned_plug,
                    size,
                    dist_to_next_pin));
                clear_plug_padded (old_loc);
                pad = 0;
                *convert_to_pinned_p = TRUE;
                record_interesting_data_point (idp_converted_pin);

                return 0;
            }
        }
#endif //SHORT_PLUGS

        if ((old_loc == 0) || (pad != 0))
        {
            //allocating a non plug or a gap, so reset the start region
            generation_allocation_context_start_region (gen) = generation_allocation_pointer (gen);
        }

        generation_allocation_pointer (gen) += size + pad;
        assert (generation_allocation_pointer (gen) <= generation_allocation_limit (gen));

        if ((pad > 0) && (to_gen_number >= 0))
        {
            generation_free_obj_space (generation_of (to_gen_number)) += pad;
        }

#ifdef FREE_USAGE_STATS
        generation_allocated_since_last_pin (gen) += size;
#endif //FREE_USAGE_STATS

        dprintf (3, ("aic: old: %p ptr: %p, limit: %p, sr: %p, res: %p, pad: %zd",
            old_loc,
            generation_allocation_pointer (gen), generation_allocation_limit (gen),
            generation_allocation_context_start_region (gen),
            result, (size_t)pad));

        assert (result + pad);
        return result + pad;
    }
}

CObjectHeader* gc_heap::allocate_uoh_object (size_t jsize, uint32_t flags, int gen_number, int64_t& alloc_bytes)
{
    alloc_context acontext;
    acontext.init();

#if HOST_64BIT
    size_t maxObjectSize = (INT64_MAX - 7 - Align(min_obj_size));
#else
    size_t maxObjectSize = (INT32_MAX - 7 - Align(min_obj_size));
#endif

    if (jsize >= maxObjectSize)
    {
        if (GCConfig::GetBreakOnOOM())
        {
            GCToOSInterface::DebugBreak();
        }
        return NULL;
    }

    size_t size = AlignQword (jsize);
    int align_const = get_alignment_constant (FALSE);
    size_t pad = 0;
#ifdef FEATURE_LOH_COMPACTION
    if (gen_number == loh_generation)
    {
        pad = Align (loh_padding_obj_size, align_const);
    }
#endif //FEATURE_LOH_COMPACTION

    assert (size >= Align (min_obj_size, align_const));
#ifdef _MSC_VER
#pragma inline_depth(0)
#endif //_MSC_VER
    if (! allocate_more_space (&acontext, (size + pad), flags, gen_number))
    {
        return 0;
    }

#ifdef _MSC_VER
#pragma inline_depth(20)
#endif //_MSC_VER

#ifdef FEATURE_LOH_COMPACTION
    // The GC allocator made a free object already in this alloc context and
    // adjusted the alloc_ptr accordingly.
#endif //FEATURE_LOH_COMPACTION

    uint8_t*  result = acontext.alloc_ptr;

    assert ((size_t)(acontext.alloc_limit - acontext.alloc_ptr) == size);
    alloc_bytes += size;

    CObjectHeader* obj = (CObjectHeader*)result;

    assert (obj != 0);
    assert ((size_t)obj == Align ((size_t)obj, align_const));

    return obj;
}

#ifdef ARENA_SCOPES

// Arena scope prototype. See arena_state in gcpriv.h for the model and the
// locking rules. Regions only, workstation and server GC.

void gc_heap::arena_initialize()
{
    arena_enabled_p = GCConfig::GetGCArenaScopes();
#ifdef ARENA_CHECKER
    int64_t verify_close = GCConfig::GetGCArenaVerifyClose();
    arena_verify_close_p = arena_enabled_p && (verify_close != 0);
    arena_verify_count_p = arena_verify_close_p && (verify_close == 2);
    arena_verify_suspensions = 0;
    arena_verify_found = arena_violation_none;
    arena_safe_check_p = false;
    arena_verify_check_thread = nullptr;
    arena_verify_miss_p = false;
    arena_verify_target = nullptr;
#endif //ARENA_CHECKER
    arena_region_gc_index = SIZE_MAX;
    arena_busy_count = 0;
    arena_reset_bytes_since_gc = 0;
    // Set by arena_note_escape_barrier (can arm at the first Open) and
    // arena_note_armed (armed); false until the first successful enter.
    arena_safe_p = false;
    arena_can_arm_p = false;
    g_gc_arena_scopes_requested = arena_enabled_p;
    arena_unlocked_alloc_bytes = 0;
    arena_open_list = nullptr;
    memset (arena_counters, 0, sizeof (arena_counters));
#ifdef _DEBUG
    int64_t bgc_test = GCConfig::GetGCArenaBgcTest();
    // The hooks that exist (ARENA_BGC_HOOK and the EE's hook 3). 5, 7 and 8 of
    // the design are rules this branch does not have; nothing reads them.
    arena_bgc_test_hook = ((bgc_test == 1) || (bgc_test == 2) || (bgc_test == 3) || (bgc_test == 4) ||
                           (bgc_test == 6) || (bgc_test == 9)) ? (int)bgc_test : 0;
    int64_t test_gcs = GCConfig::GetGCArenaTestGCsBeforeEnterLock();
    arena_test_gcs_before_enter_lock = (test_gcs > 0)
        ? (int)min (test_gcs, (int64_t)8)
        : ((test_gcs == -1) ? -1 : 0);
    arena_test_hook_skip_p = false;
#endif //_DEBUG
#ifdef ARENA_CHECKER
    arena_poison_initialize();
#endif //ARENA_CHECKER
}

#ifdef ARENA_CHECKER

// GCArenaPoisonReset: a detector for use of memory after its scope was reset,
// independent of the escape tracking and the close check it tests. At every
// reset each region of the scope goes into a FIFO quarantine instead of being
// cached or freed, so nothing reuses it until GCArenaPoisonQuarantine later
// regions have followed it (fewer when the quarantine would hold more than
// arena_quarantine_max_bytes committed, or the GC runs out of free regions).
// Mode 1 fills the scope's objects (headers and method table words included)
// with a poison word that points into a reserved, never committed range;
// mode 2 instead decommits the region, so that any read or write faults at
// the instruction that does it. The SIGSEGV handler asks arena_poison_fault
// about the fault address and aborts with ARENA USE AFTER RESET when it is
// either. To keep the cached-region behavior (lock-free enters) the reset
// caches a fresh region from the free list, committed as far as the old one
// was handed out.
static const size_t arena_poison_span = 0x10000;

void gc_heap::arena_poison_initialize()
{
    arena_poison_mode = 0;
    arena_quarantine = nullptr;
    arena_quarantine_capacity = 0;
    arena_quarantine_first = 0;
    arena_quarantine_count = 0;
    arena_poison_seq = 0;
    arena_quarantine_bytes = 0;
    arena_poison_base = nullptr;

    int64_t mode = GCConfig::GetGCArenaPoisonReset();
    if (!arena_enabled_p || (mode <= 0))
    {
        return;
    }

    int64_t capacity = GCConfig::GetGCArenaPoisonQuarantine();
    capacity = max ((int64_t)1, min (capacity, (int64_t)(1 << 20)));
    arena_quarantine_entry* ring = new (nothrow) arena_quarantine_entry[(size_t)capacity];
    uint8_t* base = (uint8_t*)GCToOSInterface::VirtualReserve ((size_t)capacity * arena_poison_span, arena_poison_span, 0);
    if ((ring == nullptr) || (base == nullptr))
    {
        delete[] ring;
        if (base != nullptr)
        {
            GCToOSInterface::VirtualRelease (base, (size_t)capacity * arena_poison_span);
        }
        fprintf (stderr, "ARENA POISON OFF: cannot allocate a quarantine of %lld regions\n", (long long)capacity);
        fflush (stderr);
        return;
    }

    memset (ring, 0, sizeof (arena_quarantine_entry) * (size_t)capacity);
    arena_quarantine = ring;
    arena_quarantine_capacity = (size_t)capacity;
    arena_poison_base = base;
    arena_poison_mode = (mode >= 2) ? 2 : 1;
}

// Quarantined regions may hold at most this many committed bytes (mode 1
// keeps the poisoned objects committed); older entries leave early beyond it.
static const size_t arena_quarantine_max_bytes = (size_t)2 * 1024 * 1024 * 1024;

// Server GC: the quarantine ring is global and every heap's closes put
// regions in it, so its changes take arena_quarantine_lock (after the caller's
// more_space_lock_soh; nothing else is taken under it except check_commit_cs).
// Workstation GC changes the ring under more_space_lock_soh (or with the EE
// suspended) and takes no lock.
// The lock is a plain spin that never leaves cooperative mode. The caller is
// in the middle of a reset (the scope's regions are its own only because no
// GC can run), and enter_spin_lock would let a waiting thread go preemptive:
// a GC could then fold the scope under it, and the reset would go on to
// quarantine regions the GC had already freed. Every holder is in cooperative
// mode and holds it for a bounded time without waiting for anything that can
// need a GC, so a suspension waits for the holders and spinners alike, and
// the oracle, which changes the ring with the EE suspended, never finds it held.
void gc_heap::arena_enter_quarantine_lock()
{
#ifdef MULTIPLE_HEAPS
    uint32_t spins = 0;
    while (Interlocked::CompareExchange (&arena_quarantine_lock, (int32_t)1, (int32_t)0) != 0)
    {
        if ((++spins % 64) == 0)
        {
            GCToOSInterface::YieldThread (0);
        }
        else
        {
            YieldProcessor();
        }
    }
#endif //MULTIPLE_HEAPS
}

void gc_heap::arena_leave_quarantine_lock()
{
#ifdef MULTIPLE_HEAPS
    assert (arena_quarantine_lock == 1);
    VolatileStore (&arena_quarantine_lock, (int32_t)0);
#endif //MULTIPLE_HEAPS
}

#ifdef MULTIPLE_HEAPS
// Server GC: moves a region that is on no list (quarantined, or leaving the
// quarantine) from its heap to hpd, with its committed bytes in the per-heap
// books (Debug). The region holds no live object.
void gc_heap::arena_move_region_heap (heap_segment* region, gc_heap* hpd)
{
    gc_heap* hp = heap_segment_heap (region);
    if (hp == hpd)
    {
        return;
    }
#ifdef _DEBUG
    int oh = heap_segment_oh (region);
    size_t committed = heap_segment_committed (region) - get_region_start (region);
    check_commit_cs.Enter();
    assert (hp->committed_by_oh_per_heap[oh] >= committed);
    hp->committed_by_oh_per_heap[oh] -= committed;
    hpd->committed_by_oh_per_heap[oh] += committed;
    check_commit_cs.Leave();
#endif //_DEBUG
    set_heap_for_contained_basic_regions (region, hpd);
}
#endif //MULTIPLE_HEAPS

// Releases the oldest quarantined region to the free list (this heap's, in
// server GC: a region quarantined by another heap's close moves to this heap
// first, since only this heap's lock is held). The caller holds
// more_space_lock_soh (the EE may be suspended too, by the oracle; server GC
// holds no allocation lock then) and, in server GC, arena_quarantine_lock.
void gc_heap::arena_quarantine_evict_oldest()
{
    assert (arena_quarantine_count > 0);
    arena_quarantine_entry* oldest = &arena_quarantine[arena_quarantine_first];
    heap_segment* old_region = oldest->region;
    bool usable_p = true;
    if (oldest->raw_decommitted != 0)
    {
        // Mode 2: the first page, decommitted behind the GC's books.
        usable_p = GCToOSInterface::VirtualCommit (oldest->start, oldest->raw_decommitted);
    }
    // Unpublished before the region can be reused.
    VolatileStore (&oldest->region, (heap_segment*)nullptr);
    assert (arena_quarantine_bytes >= oldest->bytes);
    arena_quarantine_bytes -= oldest->bytes;
    if (usable_p)
    {
#ifdef MULTIPLE_HEAPS
        arena_move_region_heap (old_region, __this);
#endif //MULTIPLE_HEAPS
        arena_release_region (old_region, nullptr, false);
    }
    else
    {
        // Leaked: it stays flagged arena on no list.
        fprintf (stderr, "ARENA POISON: recommitting quarantined region %p failed; it is not reused\n", oldest->start);
        fflush (stderr);
    }
    arena_quarantine_first = (arena_quarantine_first + 1) % arena_quarantine_capacity;
    arena_quarantine_count--;
}

// Puts a region of a scope being reset into the quarantine, evicting the
// oldest entries to the free list when the ring is full or holds too many
// committed bytes. objects_end ends the scope's objects in the region. What
// the scope did not use (mode 1), or everything (mode 2), is decommitted
// through the GC's own path, so its books stay true; in mode 2 the first page,
// which the GC keeps committed for a region, is decommitted behind its back
// and recommitted when the region leaves the quarantine. The caller holds
// more_space_lock_soh (the EE may be suspended too, by the oracle; server GC
// holds no allocation lock then). Runs on the region's heap.
void gc_heap::arena_quarantine_region (arena_state* arena, heap_segment* region, uint8_t* objects_end)
{
    assert (arena_poison_mode != 0);
    assert ((region->flags & heap_segment_flags_arena) != 0);
#ifdef MULTIPLE_HEAPS
    assert (heap_segment_heap (region) == this);
#endif //MULTIPLE_HEAPS

    arena_enter_quarantine_lock();
    if (arena_quarantine_count == arena_quarantine_capacity)
    {
        arena_quarantine_evict_oldest();
    }

    size_t slot = (arena_quarantine_first + arena_quarantine_count) % arena_quarantine_capacity;
    uint8_t* start = get_region_start (region);
    uint8_t* mem = heap_segment_mem (region);
    objects_end = max (objects_end, mem);

    if (arena_poison_mode == 1)
    {
        // From the first object's header to the end of the last object.
        size_t word = (size_t)(arena_poison_base + (slot * arena_poison_span) + (arena_poison_span / 2));
        for (size_t* p = (size_t*)(mem - plug_skew); p < (size_t*)objects_end; p++)
        {
            *p = word;
        }
        if (heap_segment_used (region) < objects_end)
        {
            heap_segment_used (region) = objects_end;
        }
    }

    heap_segment_allocated (region) = mem;
    heap_segment_next (region) = nullptr;
    if (arena_safe_p)
    {
        arena_set_escape_byte (region, GC_ARENA_ESC_NONE);
    }

    size_t raw_decommitted = 0;
    if (!never_decommit_p)
    {
        decommit_heap_segment_pages_worker (region, ((arena_poison_mode == 1) ? objects_end : mem));
        if ((arena_poison_mode == 2) && (heap_segment_committed (region) > start))
        {
            raw_decommitted = (size_t)(heap_segment_committed (region) - start);
            if (!GCToOSInterface::VirtualDecommit (start, raw_decommitted))
            {
                raw_decommitted = 0;
            }
        }
    }

    arena_quarantine_entry* entry = &arena_quarantine[slot];
    entry->start = start;
    entry->end = heap_segment_reserved (region);
    entry->objects_end = objects_end;
    entry->close_seq = arena_poison_seq;
    entry->thread_close = arena->resets;
    entry->os_thread = arena->os_thread;
    entry->bytes = (size_t)(heap_segment_committed (region) - start);
    entry->raw_decommitted = raw_decommitted;
    VolatileStore (&entry->region, region);
    arena_quarantine_count++;
    arena_quarantine_bytes += entry->bytes;

    while ((arena_quarantine_bytes > arena_quarantine_max_bytes) && (arena_quarantine_count > 1))
    {
        arena_quarantine_evict_oldest();
    }
    arena_leave_quarantine_lock();

    arena_count (arena_cnt_poison_quarantined, 1);
}

// Gives the arena a fresh idle cached region in place of the one just
// quarantined, committed up to committed_size bytes from its start (as far as
// the old one was handed out), so the thread's next scope enters it as it
// would have entered the old one. more_space_lock_soh is held (server GC: of
// this heap, the arena's, or the EE is suspended). Not counted as an acquired
// region.
void gc_heap::arena_cache_fresh_region (arena_state* arena, size_t committed_size)
{
    assert (arena->cached == nullptr);
#ifdef MULTIPLE_HEAPS
    assert (arena->heap == this);
#endif //MULTIPLE_HEAPS
    heap_segment* region = get_free_region (max_generation);
    if (region == nullptr)
    {
        // Out of regions: the quarantine gives one back early (to this heap).
        arena_enter_quarantine_lock();
        bool evicted_p = (arena_quarantine_count > 1);
        if (evicted_p)
        {
            arena_quarantine_evict_oldest();
        }
        arena_leave_quarantine_lock();
        if (evicted_p)
        {
            region = get_free_region (max_generation);
        }
    }
    if (region == nullptr)
    {
        return;
    }

    region->flags |= heap_segment_flags_arena;
    heap_segment_next (region) = nullptr;
    if (arena_safe_p)
    {
        arena_set_escape_byte (region, GC_ARENA_ESC_CLEAN);
    }
    size_t end_brick = brick_of (heap_segment_reserved (region) - 1);
    for (size_t b = brick_of (heap_segment_mem (region)); b <= end_brick; b++)
    {
        set_brick (b, -1);
    }

    uint8_t* high = get_region_start (region) + committed_size;
    if (high > heap_segment_committed (region))
    {
        grow_heap_segment (region, min (high, heap_segment_reserved (region)));
    }
    arena->cached = region;
    arena_check_cached (region, arena, "poison");
}

// Runs in the SIGSEGV handler of any thread; reads the ring without a lock.
bool gc_heap::arena_poison_fault (void* address)
{
    if ((arena_poison_mode == 0) || (arena_quarantine == nullptr))
    {
        return false;
    }

    uint8_t* a = (uint8_t*)address;
    size_t capacity = arena_quarantine_capacity;
    const char* how = nullptr;
    size_t slot = 0;
    arena_quarantine_entry* hit = nullptr;
    if ((a >= arena_poison_base) && (a < (arena_poison_base + (capacity * arena_poison_span))))
    {
        slot = (size_t)(a - arena_poison_base) / arena_poison_span;
        hit = &arena_quarantine[slot];
        how = "a poison word of a reset scope was used as a pointer or method table";
    }
    else if ((a >= g_gc_lowest_address) && (a < g_gc_highest_address))
    {
        for (size_t i = 0; i < capacity; i++)
        {
            arena_quarantine_entry* e = &arena_quarantine[i];
            if ((VolatileLoadWithoutBarrier (&e->region) != nullptr) && (a >= e->start) && (a < e->end))
            {
                slot = i;
                hit = e;
                how = "the address is in a quarantined region of a reset scope";
                break;
            }
        }
    }

    if (hit == nullptr)
    {
        return false;
    }

    fprintf (stderr,
        "ARENA USE AFTER RESET: address %p: %s. Region [%p, %p), objects up to %p, quarantine slot %zu of %zu%s, "
        "reset by OS thread %llu at reset #%llu (that thread's reset #%llu); faulting OS thread %llu; poison mode %d\n",
        address, how, hit->start, hit->end, hit->objects_end, slot, capacity,
        ((hit->region == nullptr) ? " (since released)" : ""),
        (unsigned long long)hit->os_thread, (unsigned long long)hit->close_seq, (unsigned long long)hit->thread_close,
        (unsigned long long)GCToOSInterface::GetCurrentThreadIdForLogging(), arena_poison_mode);
    fflush (stderr);
    return true;
}
#endif //ARENA_CHECKER

// Only valid for addresses inside the GC heap range. Arena regions are always
// basic regions, and the flag is cleared before the region can be reused, so
// the region info entry for any address in the region carries the flag.
bool gc_heap::arena_region_p (uint8_t* o)
{
    return ((region_of (o)->flags & heap_segment_flags_arena) != 0);
}

void gc_heap::arena_count (arena_counter_id id, int64_t value)
{
    Interlocked::ExchangeAdd64 (&arena_counters[id], value);
}

arena_state* gc_heap::arena_of (gc_alloc_context* acontext)
{
    if (acontext == nullptr)
    {
        return nullptr;
    }
#ifdef MULTIPLE_HEAPS
    uintptr_t reserved = (uintptr_t)acontext->gc_reserved_1;
    return ((reserved & 1) != 0) ? (arena_state*)(reserved - 1) : nullptr;
#else
    return (arena_state*)acontext->gc_reserved_1;
#endif //MULTIPLE_HEAPS
}

// Called by the EE's bulk-copy escape scan for a candidate word, on the
// copying thread's own context in cooperative mode: only that thread changes
// its state's region list outside a GC, and no GC runs during the call, so
// the list is stable. A closed or spilled scope has no regions (head is null)
// and its cached region is not part of the open scope, so neither matches.
// The list usually holds one region.
bool gc_heap::arena_region_in_open_scope_p (gc_alloc_context* acontext, uint8_t* o)
{
    arena_state* arena = arena_of (acontext);
    if ((arena == nullptr) || (arena->state != arena_active))
    {
        return false;
    }
    if ((o < g_gc_lowest_address) || (o >= g_gc_highest_address))
    {
        return false;
    }
    heap_segment* region = region_of (o);
    for (heap_segment* r = arena->head; r != nullptr; r = heap_segment_next (r))
    {
        if (r == region)
        {
            return true;
        }
    }
    return false;
}

gc_heap* gc_heap::arena_heap (arena_state* arena)
{
#ifdef MULTIPLE_HEAPS
    return arena->heap;
#else
    UNREFERENCED_PARAMETER(arena);
    return __this;
#endif //MULTIPLE_HEAPS
}

// The state's heap can change only while this thread waits for the lock (a
// heap count change re-homes the state with the EE suspended and leaves the
// old heap's lock decommissioned), so it is re-read until the lock taken is
// the lock of the state's heap. Server GC never holds the lock across a GC.
gc_heap* gc_heap::arena_lock_heap (arena_state* arena)
{
#ifdef MULTIPLE_HEAPS
    while (true)
    {
        gc_heap* hp = arena->heap;
        if (hp->enter_spin_lock_msl (&hp->more_space_lock_soh) != msl_entered)
        {
            continue;
        }
        if (arena->heap == hp)
        {
            return hp;
        }
        leave_spin_lock (&hp->more_space_lock_soh);
    }
#else
    UNREFERENCED_PARAMETER(arena);
    enter_spin_lock_msl (&more_space_lock_soh);
    return __this;
#endif //MULTIPLE_HEAPS
}

void gc_heap::arena_enter_list_lock()
{
#ifdef MULTIPLE_HEAPS
    enter_spin_lock (&arena_list_lock);
#else
    enter_spin_lock_msl (&more_space_lock_soh);
#endif //MULTIPLE_HEAPS
}

void gc_heap::arena_leave_list_lock()
{
#ifdef MULTIPLE_HEAPS
    leave_spin_lock (&arena_list_lock);
#else
    leave_spin_lock (&more_space_lock_soh);
#endif //MULTIPLE_HEAPS
}

#ifdef MULTIPLE_HEAPS
// Called on the owning thread in cooperative mode for a state with no regions.
// A thread that has not allocated yet gets its heaps as its first allocation
// would.
gc_heap* gc_heap::arena_heap_for_enter (alloc_context* acontext)
{
    if (acontext->get_alloc_heap() == nullptr)
    {
        balance_heaps (acontext);
    }
    gc_heap* hp = acontext->get_alloc_heap()->pGenGCHeap;
    assert (hp->heap_number < n_heaps);
    return hp;
}

// A heap count change, from change_heap_count on heap 0's thread with the EE
// suspended, after every context on the old heaps was fixed and before the free region lists of the retiring heaps move. Every
// state on a retiring heap moves, with all its regions (an open scope's and a
// cached one), to the heap that receives that heap's generations, so the
// regions fold into, and are returned to, a heap in service.
void gc_heap::arena_rehome (int new_n_heaps)
{
    for (arena_state* arena = arena_open_list; arena != nullptr; arena = arena->next_open)
    {
        gc_heap* hp = arena->heap;
        if (hp->heap_number < new_n_heaps)
        {
            continue;
        }

        gc_heap* hpd = g_heaps[hp->heap_number % new_n_heaps];
        if (arena->cached != nullptr)
        {
            arena_check_cached (arena->cached, arena, "heap count change");
        }
        heap_segment* chains[2] = { arena->head, arena->cached };
        for (int c = 0; c < 2; c++)
        {
            for (heap_segment* region = chains[c]; region != nullptr; region = heap_segment_next (region))
            {
                assert ((region->flags & heap_segment_flags_arena) != 0);
                assert (heap_segment_heap (region) == hp);
#ifdef _DEBUG
                int oh = heap_segment_oh (region);
                size_t committed = heap_segment_committed (region) - get_region_start (region);
                assert (hp->committed_by_oh_per_heap[oh] >= committed);
                hp->committed_by_oh_per_heap[oh] -= committed;
                hpd->committed_by_oh_per_heap[oh] += committed;
#endif //_DEBUG
                set_heap_for_contained_basic_regions (region, hpd);
            }
        }
        arena->heap = hpd;
        arena_count (arena_cnt_rehomed, 1);
    }

#ifdef ARENA_CHECKER
    // GCArenaPoisonReset: quarantined regions are on no list either. They
    // move with their heap's generations, so the per-heap committed books
    // stay true; eviction later moves each to the evicting heap anyway.
    for (size_t i = 0; i < arena_quarantine_count; i++)
    {
        heap_segment* region = arena_quarantine[(arena_quarantine_first + i) % arena_quarantine_capacity].region;
        gc_heap* hp = heap_segment_heap (region);
        if (hp->heap_number >= new_n_heaps)
        {
            arena_move_region_heap (region, g_heaps[hp->heap_number % new_n_heaps]);
        }
    }
#endif //ARENA_CHECKER
}

#endif //MULTIPLE_HEAPS

// Escape tracking (see arena_state in gcpriv.h). Zero-cost gating: the table
// is allocated at the first Open (arena_prepare_arm), not at GC startup, and
// null means no arena region exists. x64 and arm64 Unix only; elsewhere there is no
// table and no scope ever opens. When the table cannot be allocated the
// feature is switched off for the process, and the GC runs as it does with
// GCArenaScopes=0.
bool gc_heap::arena_allocate_escape_table()
{
#if (defined(TARGET_AMD64) || defined(TARGET_ARM64)) && defined(TARGET_UNIX)
    if (!arena_enabled_p)
    {
        return false;
    }
    if (g_gc_arena_escape_table != nullptr)
    {
        return true;
    }

    // One byte per basic region of the reserved range (fixed with regions).
    size_t lowest_index = (size_t)g_gc_lowest_address >> min_segment_size_shr;
    size_t highest_index = ((size_t)g_gc_highest_address - 1) >> min_segment_size_shr;
    size_t count = highest_index - lowest_index + 1;
    uint8_t* table = new (nothrow) uint8_t[count];
#ifdef _DEBUG
    // Test hook GCArenaTestFailEscapeTable (Checked builds only): as if the
    // allocation had failed (ArenaPlumbingNoEscapeTable).
    if (GCConfig::GetGCArenaTestFailEscapeTable() != 0)
    {
        delete[] table;
        table = nullptr;
    }
#endif //_DEBUG
    if (table == nullptr)
    {
        // No table, no scopes: the feature is off from here on (every enter is
        // inert, arena_safe_p stays false) and the process runs normally.
        arena_enabled_p = false;
        arena_can_arm_p = false;
#ifdef ARENA_CHECKER
        arena_verify_close_p = false;
        arena_verify_count_p = false;
        // Poison mode's quarantine ring stays allocated and is never used.
        arena_poison_mode = 0;
#endif //ARENA_CHECKER
        fprintf (stderr, "ARENA SCOPES OFF: the escape table (%zu bytes) could not be allocated; no scope opens\n", count);
        fflush (stderr);
        return false;
    }
    memset (table, GC_ARENA_ESC_NONE, count);

    g_gc_arena_region_shr = (uint8_t)min_segment_size_shr;
    g_gc_arena_escape_table = table - lowest_index;
    return true;
#else
    return false;
#endif //(TARGET_AMD64 || TARGET_ARM64) && TARGET_UNIX
}

// First Open (preemptive mode, called by the EE through ArenaPrepareArm):
// allocate the escape table if it does not exist yet and hand its biased
// pointer to the EE. The EE then patches the arena write barrier in (while
// the runtime is suspended), calls ArenaNoteArmed, and the first enter can
// hand out a region.
bool gc_heap::arena_prepare_arm (uint8_t** table)
{
    *table = nullptr;
    if (!arena_enabled_p || !arena_can_arm_p)
    {
        return false;
    }
    if (!arena_allocate_escape_table())
    {
        arena_can_arm_p = false;
        return false;
    }
    *table = g_gc_arena_escape_table;
    return true;
}

// Called by the EE after the arena barrier is installed and the table is
// published, before the first region is handed out (VolatileStore: release
// on weak CPUs; the VM uses an interlocked state store after this).
void gc_heap::arena_note_armed ()
{
    assert (g_gc_arena_escape_table != nullptr);
    assert (arena_can_arm_p);
    VolatileStore (&arena_safe_p, true);
}

// The EE's answer at startup: whether it can arm the arena barrier at the
// first Open (every store path can record escapes there). Scopes can open only
// if it can (arena_can_arm_p); the arena is not armed here (arena_safe_p stays
// false until arena_note_armed). If one path cannot record escapes, every
// enter is inert, and the path is named once on stderr.
void gc_heap::arena_note_escape_barrier (bool available_p, const char* uncovered)
{
    arena_can_arm_p = arena_enabled_p && available_p;
    arena_safe_p = false;
    if (arena_enabled_p && !available_p)
    {
        fprintf (stderr, "ARENA SCOPES OFF: %s does not record arena escapes; no scope opens\n",
            ((uncovered != nullptr) ? uncovered : "a store path"));
        fflush (stderr);
    }
}

// Arena regions are basic regions, so one table entry covers the region.
void gc_heap::arena_set_escape_byte (heap_segment* region, uint8_t value)
{
    assert (arena_safe_p);
    VolatileStore (&g_gc_arena_escape_table[(size_t)get_region_start (region) >> min_segment_size_shr], value);
}

uint8_t gc_heap::arena_escape_byte (heap_segment* region)
{
    assert (arena_safe_p);
    return VolatileLoad (&g_gc_arena_escape_table[(size_t)get_region_start (region) >> min_segment_size_shr]);
}

// True when a store recorded an escape from one of the scope's regions.
bool gc_heap::arena_escaped_p (arena_state* arena)
{
    if (!arena_safe_p)
    {
        return false;
    }

    for (heap_segment* region = arena->head; region != nullptr; region = heap_segment_next (region))
    {
        if (arena_escape_byte (region) > GC_ARENA_ESC_CLEAN)
        {
            return true;
        }
    }
    return false;
}

// Counts the escape recorded for a region being folded (counters 43 to 45, by
// the path that recorded the first escape).
void gc_heap::arena_count_escape (heap_segment* region)
{
    switch (arena_escape_byte (region))
    {
    case GC_ARENA_ESC_STORE:
        arena_count (arena_cnt_safe_escapes_store, 1);
        break;
    case GC_ARENA_ESC_HANDLE:
        arena_count (arena_cnt_safe_escapes_handle, 1);
        break;
    case GC_ARENA_ESC_SYNCBLOCK:
        arena_count (arena_cnt_safe_escapes_syncblock, 1);
        break;
    default:
        break;
    }
}

int64_t gc_heap::arena_get_counter (gc_alloc_context* acontext, int id)
{
    if (id == arena_cnt_open_on_context)
    {
        arena_state* arena = arena_of (acontext);
        return ((arena != nullptr) && (arena->state != arena_closed)) ? 1 : 0;
    }

    if (id == GC_ARENA_CHECKER_BUILT)
    {
#ifdef ARENA_CHECKER
        return 1;
#else
        return 0;
#endif //ARENA_CHECKER
    }

    if (id == GC_ARENA_SCOPES_ENABLED)
    {
        return (arena_enabled_p && arena_can_arm_p) ? 1 : 0;
    }

    if (id == GC_ARENA_ARMED)
    {
        return arena_safe_p ? 1 : 0;
    }

    if (id == GC_ARENA_LAST_CLOSE_RESET)
    {
        arena_state* arena = arena_of (acontext);
        return ((arena != nullptr) && arena->last_close_reset) ? 1 : 0;
    }

    if (id == GC_ARENA_STATE_HEAP_IN_SERVICE)
    {
#ifdef MULTIPLE_HEAPS
        // The caller is in cooperative mode, so no heap count change runs
        // between the two reads.
        arena_state* arena = arena_of (acontext);
        return ((arena == nullptr) || (arena->heap->heap_number < n_heaps)) ? 1 : 0;
#else
        return 1;
#endif //MULTIPLE_HEAPS
    }

    if ((id == GC_ARENA_LAST_ENTER) || (id == GC_ARENA_NOTED_FOLDS) || (id == GC_ARENA_NOTED_RESETS) ||
        (id == GC_ARENA_COLLECTION_FOLDS))
    {
        arena_state* arena = arena_of (acontext);
        if (arena == nullptr)
        {
            return 0;
        }
        return (id == GC_ARENA_LAST_ENTER) ? (int64_t)arena->last_enter :
               ((id == GC_ARENA_NOTED_FOLDS) ? (int64_t)arena->noted_folds :
                ((id == GC_ARENA_NOTED_RESETS) ? (int64_t)arena->noted_resets : (int64_t)arena->noted_collection_folds));
    }

    if (id == GC_ARENA_BARRIER_INSTALLED)
    {
        return arena_barrier_installed_p ? 1 : 0;
    }

    if (id == GC_ARENA_BGC_TEST_HOOK)
    {
#ifdef _DEBUG
        return arena_bgc_test_hook;
#else
        return 0;
#endif //_DEBUG
    }

    if (id == arena_cnt_cached_on_context)
    {
        arena_state* arena = arena_of (acontext);
        return ((arena != nullptr) && (arena->cached != nullptr)) ? 1 : 0;
    }

    if ((id < 0) || (id >= arena_cnt_count))
    {
        return 0;
    }

    return Interlocked::ExchangeAdd64 (&arena_counters[id], (int64_t)0);
}

// Called on the owning thread in cooperative mode.
bool gc_heap::arena_enter (alloc_context* acontext)
{
    // Scopes open only with complete escape tracking (see
    // arena_note_escape_barrier). Background GC is allowed: the gate below
    // keeps every scope out while one runs (stage 2a).
    if ((acontext == nullptr) || !arena_safe_p)
    {
        arena_count (arena_cnt_inert_enters, 1);
        return false;
    }

    // Background GC (arena_bgc_gate_p): no scope opens while one is in
    // progress. The gate is set with the EE suspended, so this enter either
    // ran before that suspension (its scope was folded at the BGC's start) or
    // reads it set. The waits for a lock below can let a GC run, so the gate
    // is tested again after arena_lock_heap.
    if (arena_bgc_gate_p() && !ARENA_BGC_HOOK (1))
    {
        arena_state* gated = arena_of (acontext);
        if (gated != nullptr)
        {
            gated->last_enter = GC_ARENA_ENTER_BGC;
        }
        arena_count (arena_cnt_inert_enters, 1);
        arena_count (arena_cnt_bgc_inert_enters, 1);
        return false;
    }

    arena_state* arena = arena_of (acontext);
    if (arena == nullptr)
    {
        arena = new (nothrow) arena_state();
        if (arena == nullptr)
        {
            arena_count (arena_cnt_inert_enters, 1);
            return false;
        }
        // Invariant, checked in every build: arena_state is alignas(128) and
        // its size is a multiple of 128 (gcpriv.h), so two threads' states
        // never share a cache line. aligned new (C++17) is what must provide
        // this; if it ever does not, stop rather than share lines silently.
        if (((uintptr_t)arena & 127) != 0)
        {
            fprintf (stderr, "ARENA FATAL: arena_state %p is not 128-byte aligned\n", arena);
            fflush (stderr);
            FATAL_GC_ERROR();
        }
        arena->owner = acontext;
#ifdef ARENA_CHECKER
        arena->os_thread = GCToOSInterface::GetCurrentThreadIdForLogging();
#endif //ARENA_CHECKER
#ifdef MULTIPLE_HEAPS
        // Before the state is on the list, where a GC can see it.
        arena->heap = arena_heap_for_enter (acontext);
#endif //MULTIPLE_HEAPS

        // Registered once, for the life of the thread's allocation context.
        arena_enter_list_lock();
        arena->prev_open = nullptr;
        arena->next_open = arena_open_list;
        if (arena_open_list != nullptr)
        {
            arena_open_list->prev_open = arena;
        }
        arena_open_list = arena;
        arena_leave_list_lock();

#ifdef MULTIPLE_HEAPS
        // The alloc heap moves into the state (see arena_state::alloc_heap).
        arena->alloc_heap = acontext->gc_reserved_1;
        acontext->gc_reserved_1 = (void*)((uintptr_t)arena | 1);
#else
        acontext->gc_reserved_1 = arena;
#endif //MULTIPLE_HEAPS
    }
    else if (arena->state != arena_closed)
    {
        // The thread already has a scope open. Ownership rule O4b
        // (docs/ec-ownership-design.md): one that is active and holds no
        // object is recycled, closed empty (nothing folded, nothing recorded,
        // its region back in the cache) and replaced by this enter. Such a
        // scope was abandoned (its Dispose ran on another thread, or never),
        // and no GC would ever spill it (arena_on_gc_start leaves a scope
        // with no object active), so every later enter on this thread would
        // be inert. An enter nested in an outer scope that has not allocated
        // yet replaces it the same way: the outer scope's own close then
        // finds its token gone (ArenaScope.Dispose) and does nothing.
        //
        // O4: a scope that was spilled (by a GC, for lack of a region, or at
        // a suspension) holds no region and allocates from gen0; it is closed
        // (nothing to check or reset, and its fold was recorded when it
        // spilled) and replaced as well. So a scope whose Dispose never runs
        // on this thread costs it at most the enters until a GC.
        if (!arena->diverting &&
            ((arena->state == arena_spilled) ||
             ((arena->state == arena_active) && arena_no_object_p (arena, acontext))))
        {
            arena_exit (acontext, false);
            assert (arena->state == arena_closed);
            arena_count (arena_cnt_recycled_enters, 1);
        }
        else
        {
            // Nested enter.
            arena->last_enter = GC_ARENA_ENTER_OTHER;
            arena_count (arena_cnt_inert_enters, 1);
            return false;
        }
    }

    // The wrong-hint bound (see arena_note_close): an enter during a pause is
    // inert. The last one of the pause starts the history afresh.
    if (arena->pause_left != 0)
    {
        if (--arena->pause_left == 0)
        {
            arena->close_history = 0;
        }
        arena->last_enter = GC_ARENA_ENTER_BOUND;
        arena_count (arena_cnt_wrong_hint_inert, 1);
        return false;
    }

    // Keeps a cached region past the next GC (see arena_on_gc_start).
    arena->entered_since_gc = true;

    // Start in the cached region without any lock. Only this thread and a GC
    // (which cannot run while this thread is in cooperative mode here) look
    // at the cached region.
    heap_segment* cached = arena->cached;
    if ((cached != nullptr) && (settings.pause_mode != pause_no_gc))
    {
        arena_check_cached (cached, arena, "enter");
        // The state gives up the cached region before its scope is active, so
        // I1 of arena_state::cached holds at every point.
        arena->cached = nullptr;
        arena_start_scope (arena, acontext);
        arena_set_escape_byte (cached, GC_ARENA_ESC_CLEAN);
        arena->head = cached;
        arena->tail = cached;
        arena_heap (arena)->arena_hand_first_quantum (arena, acontext);
        arena_update_busy (arena);
        arena->last_enter = GC_ARENA_ENTER_OPENED;
        arena_count (arena_cnt_lock_free_enters, 1);
        arena_count (arena_cnt_scopes_opened, 1);
        arena_check_enter_ok();
        return true;
    }

#ifdef MULTIPLE_HEAPS
    // A scope that starts without a cached region takes its regions from the
    // heap the thread allocates on now.
    if (arena->cached == nullptr)
    {
        arena->heap = arena_heap_for_enter (acontext);
    }
#endif //MULTIPLE_HEAPS
#ifdef _DEBUG
    // Test hook GCArenaTestGCsBeforeEnterLock (Checked builds only): GCs
    // started just before this enter waits for the allocation lock, as if it
    // had waited across them. -1 starts one non-blocking gen2 GC (a background
    // GC), so the gate re-check after the lock is exercised (ArenaBgc hook 2).
    if (arena_test_gcs_before_enter_lock == -1)
    {
        arena_test_hook_skip_p = !arena_test_hook_skip_p;
        if (arena_test_hook_skip_p)
        {
#ifdef MULTIPLE_HEAPS
            arena->heap->vm_heap->GarbageCollect (max_generation, false, collection_non_blocking);
#else
            vm_heap->GarbageCollect (max_generation, false, collection_non_blocking);
#endif //MULTIPLE_HEAPS
        }
    }
    else if (arena_test_gcs_before_enter_lock > 0)
    {
        arena_test_hook_skip_p = !arena_test_hook_skip_p;
        if (arena_test_hook_skip_p)
        {
            for (int i = 0; i < arena_test_gcs_before_enter_lock; i++)
            {
#ifdef MULTIPLE_HEAPS
                arena->heap->arena_trigger_gen0();
#else
                enter_spin_lock_msl (&more_space_lock_soh);
                arena_trigger_gen0();
                leave_spin_lock (&more_space_lock_soh);
#endif //MULTIPLE_HEAPS
            }
        }
    }
#endif //_DEBUG
    gc_heap* hp = arena_lock_heap (arena);

    if (settings.pause_mode == pause_no_gc)
    {
        leave_spin_lock (&hp->more_space_lock_soh);
        arena->last_enter = GC_ARENA_ENTER_OTHER;
        arena_count (arena_cnt_inert_enters, 1);
        return false;
    }

    // A background GC may have started while this thread waited, here or in
    // arena_enter_list_lock's wait (the first-enter path; both paths end at
    // arena_lock_heap). One re-check covers both waits.
    if (arena_bgc_gate_p() && !ARENA_BGC_HOOK (1) && !ARENA_BGC_HOOK (2))
    {
        leave_spin_lock (&hp->more_space_lock_soh);
        arena->last_enter = GC_ARENA_ENTER_BGC;
        arena_count (arena_cnt_inert_enters, 1);
        arena_count (arena_cnt_bgc_inert_enters, 1);
        return false;
    }

    // With a cached region the scope gets its first region now. The state
    // gives it up before the scope is active (I1 of arena_state::cached).
    heap_segment* region = arena->cached;
    if (region != nullptr)
    {
        arena_check_cached (region, arena, "enter under the lock");
        arena->cached = nullptr;
    }
    arena_start_scope (arena, acontext);
    if (region != nullptr)
    {
        arena_set_escape_byte (region, GC_ARENA_ESC_CLEAN);
        arena->head = region;
        arena->tail = region;
        hp->arena_hand_first_quantum (arena, acontext);
    }

    arena_update_busy (arena);
    leave_spin_lock (&hp->more_space_lock_soh);

    arena->last_enter = GC_ARENA_ENTER_OPENED;
    arena_count (arena_cnt_scopes_opened, 1);
    arena_check_enter_ok();
    return true;
}

// Opens a scope on a closed arena. The thread's gen0 quantum is retired (its
// unused part becomes a free object), so the next allocation takes the slow
// path and is served from the arena, and nothing is parked: when the scope
// closes with no GC since, the thread takes the span back
// (arena_take_back_gen0); otherwise its next ordinary allocation takes a
// fresh gen0 quantum.
void gc_heap::arena_start_scope (arena_state* arena, alloc_context* acontext)
{
    assert (arena->state == arena_closed);
    arena_retire_gen0_quantum (arena, acontext);

    arena->head = nullptr;
    arena->tail = nullptr;
    arena->diverting = false;
    arena->region_gc_tried = false;
    arena->state = arena_active;
}

// The JIT's and the runtime's allocation fast paths (runtime/<arch>/AllocFast.S,
// runtime/portable/AllocFast.cpp) bump-allocate any object, strings and arrays
// included, that fits below the context's limit; only the slow path sends an
// object of loh_size_threshold bytes or more to the large object heap. They
// rely on no allocation context ever exposing that much space, which gen0
// quanta never do. An arena quantum is capped the same way: limit - pad, the
// space the context exposes, stays below loh_size_threshold, whatever
// arena_quantum or a cached region allows.
size_t gc_heap::arena_context_cap()
{
    size_t pad = Align (min_obj_size);
    size_t span = ((loh_size_threshold - 1) / Align (1)) * Align (1);
    return span + pad;
}

// Keeps arena_busy_count in step with whether this state is idle (closed with
// no cached region). Called by the owning thread after it changes the state
// (possibly without more_space_lock_soh) or by the GC with the EE suspended.
void gc_heap::arena_update_busy (arena_state* arena)
{
    bool busy = (arena->state != arena_closed) || (arena->cached != nullptr);
    if (busy != arena->busy)
    {
        arena->busy = busy;
        if (busy)
        {
            Interlocked::Increment (&arena_busy_count);
        }
        else
        {
            Interlocked::Decrement (&arena_busy_count);
        }
    }
}

// Called on the owning thread in cooperative mode. checked_reset_p: the EE's
// close check ran for this close and found no reference of the closing thread
// into the scope. A scope is reset only when that check allowed it and no
// escape was recorded; otherwise it folds. Returns an arena_close_outcome.
int gc_heap::arena_exit (alloc_context* acontext, bool checked_reset_p)
{
    arena_state* arena = arena_of (acontext);
    if ((arena == nullptr) || (arena->state == arena_closed))
    {
        return arena_close_none;
    }
    // Nothing to reset or fold: the scope holds no object (nothing allocated,
    // with or without the cached region it took at enter, or a GC folded the
    // scope), or the scope spilled into gen0.
    bool empty_p = (arena->state != arena_active) || arena_no_object_p (arena, acontext);
    // Set by arena_reset_scope; anything else folds.
    arena->last_close_reset = false;

    // Reset the scope only with no recorded escape and only when the EE's
    // close check of the closing thread's roots found nothing; otherwise the
    // scope is folded (the barrier set the cards of every outside heap slot
    // that refers into it). A scope opened only with arena_safe_p.
    bool reuse_p = false;
    bool escaped_p = false;
    if (arena->state == arena_active)
    {
        // Escape bytes only go from clean to escaped while the scope is open,
        // and a scope with no recorded escape cannot gain one while its own
        // thread closes it: nothing outside that thread refers to it.
        assert (arena_safe_p);
        escaped_p = arena_escaped_p (arena);
        // A scope that holds no object closes empty whatever the EE's check
        // said (it does not run for one: arena_get_close_ranges returns no
        // range): nothing can refer into it, so its region, if it has one,
        // goes back to the thread's cache instead of being folded empty into
        // gen0 and charged, and the close is not recorded for the wrong-hint
        // bound (arena_note_close). Otherwise empty scopes would count in a
        // thread's fold history.
        reuse_p = (!escaped_p && checked_reset_p) || empty_p;
    }

    // One region, no oracle: reset without any lock (the region
    // and the context belong to this thread; a GC cannot run meanwhile).
    // Poison mode quarantines the region, which needs the lock.
#ifdef ARENA_CHECKER
    bool checker_p = arena_verify_close_p || (arena_poison_mode != 0);
#else
    const bool checker_p = false;
#endif //ARENA_CHECKER
    if (reuse_p && !checker_p && (arena->state == arena_active) &&
        ((arena->head == nullptr) || (heap_segment_next (arena->head) == nullptr)))
    {
        assert (!arena->diverting);
        arena_heap (arena)->arena_reset_scope (arena, acontext);
        arena->state = arena_closed;
        arena_update_busy (arena);
        arena_count (arena_cnt_scopes_closed, 1);
        if (!empty_p)
        {
            arena_note_close (arena, false);
        }
        // The scope is closed: whatever happens now cannot change how.
        if (arena_reset_budget_reached_p())
        {
#ifdef MULTIPLE_HEAPS
            // Server GC starts the GC without an allocation lock.
            arena_heap (arena)->arena_pace_reset_budget();
#else
            enter_spin_lock_msl (&more_space_lock_soh);
            arena_pace_reset_budget();
            leave_spin_lock (&more_space_lock_soh);
#endif //MULTIPLE_HEAPS
        }
        return (empty_p ? arena_close_empty : arena_close_reset);
    }

    // Fold tails are decommitted after the lock is released (audit finding 8).
    arena_decommit_list deferred;
    deferred.count = 0;

    gc_heap* hp = arena_lock_heap (arena);
#ifdef MULTIPLE_HEAPS
    // False once the oracle's suspension has released the heap's lock (below).
    bool locked_p = true;
#endif //MULTIPLE_HEAPS

    // A GC while this thread waited for the lock folds an escaped scope itself
    // (counted there, counter 46).
    if (escaped_p && (arena->state == arena_active))
    {
        arena_count (arena_cnt_safe_escaped_closes, 1);
    }

    // A GC while this thread waited for the lock may have folded the scope.
    empty_p = empty_p || (arena->state != arena_active) || (arena->head == nullptr);
    bool folded_p;
#ifdef ARENA_CHECKER
    // The oracle checks only the closes decided to reset.
    if (arena_verify_close_p && (arena->state == arena_active) && reuse_p)
    {
        // The check and the fold (or reset) happen under one suspension, so no
        // reference can be stored between them.
#ifdef MULTIPLE_HEAPS
        // Server GC never holds an allocation lock while the EE is suspended
        // (a heap count change decommissions the locks of retiring heaps).
        // With the EE suspended no other thread touches the state's heap's
        // allocator, and the state may have been re-homed meanwhile.
        leave_spin_lock (&hp->more_space_lock_soh);
        locked_p = false;
        arena_verify_suspend();
        hp = arena->heap;
#else
        arena_verify_suspend();
#endif //MULTIPLE_HEAPS
        // A collection can run while this thread waits to suspend the EE, and
        // it folds the scope (arena_verify_suspend). Such a scope closes as a
        // spilled one: its close records nothing. Without this look the close
        // recorded a reset for a scope a collection had taken (found by the
        // tests' cross-check of the wrong-hint history, ArenaFoldPressure's
        // oracle child).
        empty_p = empty_p || (arena->state != arena_active) || (arena->head == nullptr);
        // Every reference the oracle finds into a scope decided to reset is a
        // missed escape (counter 53, or 52 for roots of the closing thread,
        // which the close check missed); in counting mode the scope is then
        // folded instead, so that its objects stay valid.
        arena_safe_check_p = true;
        bool violated_p = arena_verify_suspended (arena, arena_safe_check_p);
        arena_safe_check_p = false;
        folded_p = hp->arena_exit_locked (arena, acontext, reuse_p && !violated_p, &deferred);
        arena_verify_restart();
    }
    else
#endif //ARENA_CHECKER
    {
        folded_p = hp->arena_exit_locked (arena, acontext, reuse_p, &deferred);
    }
    arena_update_busy (arena);

    // After the oracle has restarted the EE, never under its suspension, and
    // after the scope was reset or folded (the GC cannot change which).
#ifdef MULTIPLE_HEAPS
    // Server GC drops the allocation lock around a GC; pacing runs without it.
    if (locked_p)
    {
        leave_spin_lock (&hp->more_space_lock_soh);
    }
    // The fold's decommits run here, outside the lock and before the pacing
    // GC, as on workstation GC below: that GC can return a just-folded region
    // to a free list (which records its committed bytes) or hand it to
    // another owner, and a decommit after it would take pages from under
    // either. This thread is in cooperative mode from the fold to here, so
    // no GC can run in between.
    hp->arena_decommit_deferred (&deferred);
    if (folded_p)
    {
        hp->arena_pace_gen0();
    }
    else
    {
        hp->arena_pace_reset_budget();
    }
#else
    if (folded_p)
    {
        // The pacing GC below can return a just-folded region to a free list,
        // which records its committed bytes; a decommit after that would
        // change the bytes behind the list's accounting (Checked free-region
        // verify). So release the lock, run the fold's decommits, then take
        // the lock again for the pacing GC (audit finding 8).
        leave_spin_lock (&more_space_lock_soh);
        arena_decommit_deferred (&deferred);
        enter_spin_lock_msl (&more_space_lock_soh);
        arena_pace_gen0();
        leave_spin_lock (&more_space_lock_soh);
    }
    else
    {
        arena_pace_reset_budget();
        leave_spin_lock (&more_space_lock_soh);
    }
#endif //MULTIPLE_HEAPS

    // Nothing is deferred any more: both paths above ran the fold's decommits
    // before their pacing GC.
    assert (deferred.count == 0);

    arena_count (arena_cnt_scopes_closed, 1);
    // A spilled scope's close records nothing: its fold was recorded when it
    // spilled, or was a collection's and is not recorded at all (see
    // arena_note_close).
    if (folded_p && !empty_p)
    {
        arena_note_close (arena, true);
    }
    else if (!empty_p)
    {
        arena_note_close (arena, false);
    }
    return (empty_p ? arena_close_empty : (folded_p ? arena_close_folded : arena_close_reset));
}

// An active scope holds no object: it has no region, or only one whose
// objects end at its start (the context's quantum, if it is in that region,
// ends the objects; otherwise the allocated mark does), as
// arena_get_close_ranges reads it. Owning thread in cooperative mode, or the
// EE suspended.
bool gc_heap::arena_no_object_p (arena_state* arena, alloc_context* acontext)
{
    heap_segment* head = arena->head;
    if (head == nullptr)
    {
        return true;
    }
    if (heap_segment_next (head) != nullptr)
    {
        return false;
    }
    uint8_t* start = heap_segment_mem (head);
    uint8_t* end = heap_segment_allocated (head);
    uint8_t* point = acontext->alloc_ptr;
    if ((point != nullptr) && (point >= start) && (point <= end))
    {
        end = point;
    }
    return (end == start);
}

// Ownership rule O3 (docs/ec-ownership-design.md): the owning thread's scope
// is spilled where the code that opened it really suspends (an await that
// does not complete synchronously), so that nothing the thread does afterwards
// allocates into it: the method resumes elsewhere, and its Dispose there does
// nothing. A scope that holds no object gives its region back (nothing
// folded, nothing charged, nothing recorded); otherwise its regions fold into
// gen0, charged as at a close, and the fold is recorded for the wrong-hint
// bound now, since the close records nothing for a spilled scope. No GC is
// started here: the charge lowers gen0's budget and the next allocation's own
// check starts the GC, where a GC was possible anyway. The scope stays open,
// spilled: its Dispose on this thread closes it, and otherwise the thread's
// next enter recycles it (O4). Owning thread, cooperative mode.
void gc_heap::arena_spill (alloc_context* acontext)
{
    arena_state* arena = arena_of (acontext);
    if ((arena == nullptr) || (arena->state != arena_active) || arena->diverting)
    {
        return;
    }

    gc_heap* hp = arena_lock_heap (arena);
    // Tails the fold would decommit, run after the lock is released.
    arena_decommit_list deferred;
    deferred.count = 0;
    // A GC while this thread waited for the lock may have folded the scope.
    if (arena->state == arena_active)
    {
        hp->arena_fix_context (arena, acontext, TRUE, FALSE);
        if (arena_no_object_p (arena, acontext))
        {
            if (arena->head != nullptr)
            {
                hp->arena_release_region (arena->head, arena, false);
                arena->head = nullptr;
                arena->tail = nullptr;
            }
        }
        else
        {
            size_t folded = hp->arena_fold (arena, false, &deferred);
            arena_count (arena_cnt_regions_folded_suspend, (int64_t)folded);
            if (folded != 0)
            {
                arena_note_close (arena, true);
            }
        }
        arena->state = arena_spilled;
        arena_count (arena_cnt_suspend_spills, 1);
        // The context is empty (retired above): with no GC since the enter
        // the thread takes back the gen0 span it retired then.
        arena_take_back_gen0 (arena, acontext);
    }
    arena_update_busy (arena);
    leave_spin_lock (&hp->more_space_lock_soh);
    hp->arena_decommit_deferred (&deferred);
}

// The wrong-hint bound. A scope that folds costs more than no scope (its
// regions are relinked into gen0 and their committed bytes charged to the
// gen0 budget, which starts GCs, and the close check ran for nothing), so a
// thread whose scopes fold too often stops opening them for a while. Per
// thread, the last 16 closes that reset or folded are kept, one bit each.
// When more than 2 of them folded, the thread's next 1,024 enters are inert
// (counter 74), and the history starts empty when the pause ends. A fold at
// the close is recorded at the close, and so is a reset. A spill that moved a
// region (a suspension, no free region, a no-GC region) is recorded when it
// happens, not at the scope's close, which then records nothing: the close
// may never run on this thread (ownership, docs/ec-ownership-design.md H4).
// An empty close (nothing allocated, or a spill that moved no region) is not
// recorded. A window and not a run of folds: two folds and one reset,
// repeated, is a wrong hint too. Replaces the EE's per-site enter back-off
// and the close check's per-site back-off.
//
// Only a fold the scope causes itself is a wrong hint. A fold a collection
// forces (every collection folds the scopes open at its start, and a
// background GC's gate spills a scope that was still empty) says nothing
// about the hint: the scope was right and a collection came. It is not
// recorded, and the close after it records nothing, neither fold nor reset
// (owner's decision, 2026-12-12). Before that, back-to-back collections
// paused threads whose scopes were all correct: with background GC on, the
// control scopes a test runs after a fold were inert while the background GC
// ran and recorded nothing, so two background GC starts and one more fold
// within 16 recorded closes paused a thread (STRIP-NOTES (s), (t)). The cost:
// a thread whose scopes always outlive a collection is never paused and pays
// a fold per scope (measured in (t)).
//
// Why 2 of 16 (12.5 %): the measured break-even, the share of folding closes
// at which a thread does no better than without scopes, for scopes of 32 KB
// and more (smaller resets do not save time; 2026-12-11, Release, one fold
// against resets of the same size):
//                    1 thread     16 threads (12 cores)
//   workstation GC   38-56 %      43-74 %
//   server GC        47-80 %      11-15 %
// A loaded server is the worst case (each fold-paced GC costs 2 to 4 ms
// there, against 1 ms on workstation), and one rule serves both modes. The
// price: on workstation, and on a server that is not loaded, a thread whose
// scopes fold 19 to 40 % of the time is paused although it would still gain.
// A scope placed where every scope folds (a wrong hint) opens at most 3 times
// per 1,027 enters.
void gc_heap::arena_note_close (arena_state* arena, bool folded_p)
{
    const int history_bits = 16;
    const int max_folds = 2;
    const uint16_t pause_enters = 1024;

    // What was recorded, per thread, for the tests' own copy of this rule
    // (GC_ARENA_NOTED_FOLDS, GC_ARENA_NOTED_RESETS).
    if (folded_p)
    {
        arena->noted_folds++;
    }
    else
    {
        arena->noted_resets++;
    }
    uint16_t history = (uint16_t)((arena->close_history << 1) | (folded_p ? 1 : 0));
    arena->close_history = history;
    int folds = 0;
    for (int i = 0; i < history_bits; i++)
    {
        folds += (history >> i) & 1;
    }
    if (folds > max_folds)
    {
        arena->pause_left = pause_enters;
    }
}

// Reset at close: the address ranges that hold every
// object of the context's open scope, for the EE's check of the closing
// thread's roots. Called on the owning thread in cooperative mode right before
// arena_exit_checked; no GC can run in between (the thread stays in
// cooperative mode and reaches no GC-safe point). The context's quantum ends
// the objects of the region it is in; other regions end at their allocated
// mark. Empty regions are left out. Returns 0 when the close cannot reset
// the scope (no check is needed).
size_t gc_heap::arena_get_close_ranges (alloc_context* acontext, uint8_t** ranges, size_t max_ranges)
{
    arena_state* arena = arena_of (acontext);
    if ((arena == nullptr) || (arena->state != arena_active))
    {
        return 0;
    }

    // An escape was recorded: the scope folds whatever the close check would
    // find (counted in counter 42 by arena_exit).
    if (arena_escaped_p (arena))
    {
        return 0;
    }

    assert (!arena->diverting);
    uint8_t* point = acontext->alloc_ptr;
    size_t count = 0;
    for (heap_segment* region = arena->head; region != nullptr; region = heap_segment_next (region))
    {
        uint8_t* start = heap_segment_mem (region);
        uint8_t* end = heap_segment_allocated (region);
        if ((point != nullptr) && (point >= start) && (point <= end))
        {
            end = point;
        }
        if (end <= start)
        {
            continue;
        }
        if (count < max_ranges)
        {
            ranges[2 * count] = start;
            ranges[2 * count + 1] = end;
        }
        count++;
    }
    return count;
}

// Closes the scope with the outcome of the EE's close check (flags are
// GC_ARENA_CLOSE_* bits) and records it in counters 47 to 51.
void gc_heap::arena_exit_checked (alloc_context* acontext, uint32_t flags)
{
    bool fold_p = ((flags & GC_ARENA_CLOSE_FOLD) != 0);
    if (fold_p)
    {
        arena_count (arena_cnt_check_folds, 1);
    }
    if ((flags & GC_ARENA_CLOSE_STACK_HIT) != 0)
    {
        arena_count (arena_cnt_check_stack_hits, 1);
    }
    if ((flags & GC_ARENA_CLOSE_STACK_CLEARED) != 0)
    {
        arena_count (arena_cnt_check_stack_cleared, 1);
    }
    if ((flags & GC_ARENA_CLOSE_ROOT_HIT) != 0)
    {
        arena_count (arena_cnt_check_root_folds, 1);
    }
    arena_exit (acontext, !fold_p);
}

// more_space_lock_soh is held. reuse_p: reset the arena for reuse instead of
// folding it (not at thread detach). Returns true when it folded
// the arena (the scope was still active and not reset), which charged the gen0
// budget.
bool gc_heap::arena_exit_locked (arena_state* arena, alloc_context* acontext, bool reuse_p,
                                 arena_decommit_list* deferred)
{
    assert (arena->state != arena_closed);
    assert (!arena->diverting);

    bool folded_p = false;
    if ((arena->state == arena_active) && reuse_p)
    {
        arena_reset_scope (arena, acontext);
    }
    else if (arena->state == arena_active)
    {
        // The context holds the arena quantum, or nothing if a GC retired it.
        arena_fix_context (arena, acontext, TRUE, FALSE);
        size_t folded = arena_fold (arena, false, deferred);
        arena_count (arena_cnt_regions_folded_exit, (int64_t)folded);
        folded_p = true;
    }
    else
    {
        // A spilled scope allocates from gen0; its context keeps its gen0
        // quantum (empty if a GC retired it).
        assert (arena->state == arena_spilled);
        assert (arena->head == nullptr);
    }

    arena_take_back_gen0 (arena, acontext);
    arena->state = arena_closed;
    return folded_p;
}

// Closes an active scope without a GC (a reset). The context's arena
// quantum is retired, the first region is reset to empty and cached for the
// thread's next scope, and any further regions go back to the free list (the
// caller holds more_space_lock_soh when there are any). The context is left
// empty: the thread's next ordinary allocation takes a fresh gen0 quantum.
// The escape tracking and the close check showed
// that nothing refers to the scope's objects any more, so they are simply
// forgotten.
void gc_heap::arena_reset_scope (arena_state* arena, alloc_context* acontext)
{
    assert (arena->state == arena_active);
    if (arena->cached != nullptr)
    {
        // I1: a scope holds no region while its state has a cached one.
        fprintf (stderr, "ARENA FATAL: reset of state %p, which already has a cached region\n", arena);
        fflush (stderr);
        FATAL_GC_ERROR();
    }
    arena->last_close_reset = true;

    heap_segment* head = arena->head;
    // The end of the last quantum handed out in the head region, before the
    // context is trimmed.
    uint8_t* handed_end = (head != nullptr) ? heap_segment_allocated (head) : nullptr;

    uint8_t* point = acontext->alloc_ptr;
    arena_settle_enter_quantum (arena, acontext);
    if (point != 0)
    {
        // Like retire_allocation_context, but the total it corrects is the one
        // that may change without more_space_lock_soh.
        size_t unused_bytes = acontext->alloc_limit - point;
        acontext->alloc_bytes -= unused_bytes;
        Interlocked::ExchangeAdd64 (&arena_unlocked_alloc_bytes, -(int64_t)unused_bytes);
        arena_trim_quantum (point, acontext->alloc_limit);
        acontext->alloc_ptr = 0;
        acontext->alloc_limit = 0;
    }

    size_t reclaimed = 0;
#ifdef ARENA_CHECKER
    bool poison_p = (arena_poison_mode != 0);
    if (poison_p)
    {
        arena_poison_seq++;
        arena->resets++;
    }
#endif //ARENA_CHECKER
    if (head != nullptr)
    {
        heap_segment* region = heap_segment_next (head);
        while (region != nullptr)
        {
            heap_segment* next_region = heap_segment_next (region);
            reclaimed += heap_segment_allocated (region) - heap_segment_mem (region);
#ifdef ARENA_CHECKER
            if (poison_p)
            {
                arena_quarantine_region (arena, region, heap_segment_allocated (region));
            }
            else
#endif //ARENA_CHECKER
            {
                arena_release_region (region, arena, false);
            }
            region = next_region;
        }
        heap_segment_next (head) = nullptr;

        assert ((head->flags & heap_segment_flags_arena) != 0);
        uint8_t* objects_end = heap_segment_allocated (head);
        reclaimed += objects_end - heap_segment_mem (head);

        // Arena regions keep every brick at -1 (see arena_get_new_region), but
        // a find_object on one of the scope's objects (GetContainingObject, an
        // interior lookup) writes real entries for the objects it walked. Those
        // would point into the old objects; reset them. Every object the scope
        // allocated in this region lies below objects_end (allocated only
        // moves back over unused quanta, never over objects, and the bricks of
        // earlier scopes were reset by their own close).
        if (objects_end > heap_segment_mem (head))
        {
            size_t end_brick = brick_of (objects_end - 1);
            for (size_t b = brick_of (heap_segment_mem (head)); b <= end_brick; b++)
            {
                set_brick (b, -1);
            }
        }

#ifdef ARENA_CHECKER
        if (poison_p)
        {
            // A scope is reset only with no recorded escape.
            assert (arena_escape_byte (head) == GC_ARENA_ESC_CLEAN);
            // As far as the scope's quanta were handed out.
            size_t committed_size = (size_t)(handed_end - get_region_start (head));
            arena_quarantine_region (arena, head, objects_end);
            arena_cache_fresh_region (arena, committed_size);
            // An empty close (the scope held no object) reset nothing.
            if (reclaimed != 0)
            {
                arena_count (arena_cnt_regions_reset_close, 1);
                arena_count (arena_cnt_bytes_reclaimed_close, (int64_t)reclaimed);
            }
        }
        else
#endif //ARENA_CHECKER
        {
            // Everything at or above heap_segment_used is zero. Below it, only the
            // scope's objects [mem, objects_end) and whatever was dirty above the
            // last quantum handed out ([handed_end - plug_skew, used): a region
            // from the free list arrives dirty up to a high used) can be non-zero;
            // every quantum was cleared when it was handed out. Clearing the
            // second part once lets used drop to the end of the objects, so the
            // next scopes clear only what the earlier ones dirtied.
            uint8_t* zero_from = (handed_end != nullptr) ? (handed_end - plug_skew) : heap_segment_mem (head);
            if (heap_segment_used (head) > zero_from)
            {
                memclr (zero_from, (size_t)(heap_segment_used (head) - zero_from));
            }
            heap_segment_used (head) = max (objects_end, heap_segment_mem (head));
            heap_segment_allocated (head) = heap_segment_mem (head);

            // A scope is reset only with no recorded escape.
            assert (arena_escape_byte (head) == GC_ARENA_ESC_CLEAN);

            arena->cached = head;
            arena_check_cached (head, arena, "reset");
            // An empty close (the scope held no object) reset nothing.
            if (reclaimed != 0)
            {
                arena_count (arena_cnt_regions_reset_close, 1);
                arena_count (arena_cnt_bytes_reclaimed_close, (int64_t)reclaimed);
            }
        }
    }

    // Reset budget (arena_reset_gc_budget): the caller checks it once the
    // close is complete (arena_pace_reset_budget).
    if (reclaimed != 0)
    {
        Interlocked::ExchangeAdd64 (&arena_reset_bytes_since_gc, (int64_t)reclaimed);
    }

    arena->head = nullptr;
    arena->tail = nullptr;

    arena_take_back_gen0 (arena, acontext);
}

// Returns an arena region to the free region list. The caller holds
// more_space_lock_soh, or the EE is suspended for a GC.
// A region going to the free list must have no allocation context pointing
// into it: a later bump allocation would write into a free region (or one
// already handed to another owner). Fatal in every build. With the EE
// suspended (GC start, after fix_allocation_contexts retired every context)
// every live arena state's context is checked. Otherwise the caller is the
// owning thread (close, reset, detach) and only the state that held the
// region is checked: only its owner's context can point into its regions
// (see arena_fix_thread_context; nothing is ever parked), and walking
// arena_open_list would need its lock.
// A quarantined region (arena null) was reset earlier, so its owner's
// context left it then.
void gc_heap::arena_check_no_context_in (heap_segment* region, arena_state* arena, bool suspended_p)
{
    uint8_t* start = get_region_start (region);
    uint8_t* end = heap_segment_reserved (region);
    arena_state* first = suspended_p ? arena_open_list : arena;
    for (arena_state* a = first; a != nullptr; a = (suspended_p ? a->next_open : nullptr))
    {
        uint8_t* pointers[2] = { a->owner->alloc_ptr, a->owner->alloc_limit };
        for (int i = 0; i < 2; i++)
        {
            if ((pointers[i] >= start) && (pointers[i] < end))
            {
                fprintf (stderr, "ARENA FATAL: a region going to the free list [%p, %p) has an allocation context pointing into it (%s %p, state %p, scope state %d)\n",
                    start, end, ((i == 0) ? "alloc_ptr" : "alloc_limit"), pointers[i], a, (int)a->state);
                fflush (stderr);
                FATAL_GC_ERROR();
            }
        }
    }
}

// The cached region's invariants I1 (as far as one region shows it), I2, I3
// and I4 (see arena_state::cached), at each transition (where). Fatal in every
// build: a few loads and compares, once per enter or reset.
void gc_heap::arena_check_cached (heap_segment* region, arena_state* arena, const char* where)
{
    const char* broken = nullptr;
    if ((region->flags & heap_segment_flags_arena) == 0)
    {
        broken = "it is not an arena region";
    }
    else if (heap_segment_containing_free_list (region) != nullptr)
    {
        broken = "it is on a free region list";
    }
    else if (heap_segment_next (region) != nullptr)
    {
        broken = "it is linked to another region";
    }
    else if (heap_segment_allocated (region) != heap_segment_mem (region))
    {
        broken = "it is not empty";
    }
    else if (arena_safe_p && (arena_escape_byte (region) != GC_ARENA_ESC_CLEAN))
    {
        broken = "its escape byte is not clean";
    }
#ifdef MULTIPLE_HEAPS
    else if (heap_segment_heap (region) != arena->heap)
    {
        broken = "it belongs to another heap";
    }
#endif //MULTIPLE_HEAPS
    if (broken != nullptr)
    {
        fprintf (stderr, "ARENA FATAL: cached region [%p, %p) of state %p at %s: %s\n",
            get_region_start (region), heap_segment_reserved (region), arena, where, broken);
        fflush (stderr);
        FATAL_GC_ERROR();
    }
}

void gc_heap::arena_release_region (heap_segment* region, arena_state* arena, bool suspended_p)
{
    assert ((region->flags & heap_segment_flags_arena) != 0);
    arena_check_no_context_in (region, arena, suspended_p);
    region->flags &= ~(heap_segment_flags_arena | heap_segment_flags_demoted);
    if (arena_safe_p)
    {
        arena_set_escape_byte (region, GC_ARENA_ESC_NONE);
    }
    heap_segment_next (region) = nullptr;
#ifdef MULTIPLE_HEAPS
    assert (heap_segment_heap (region) == this);
#endif //MULTIPLE_HEAPS
    return_free_region (region);
}

// Called from the EE when a thread's allocation context is torn down (on that
// thread, in cooperative mode). A scope still open is closed as by exit.
void gc_heap::arena_thread_detach (alloc_context* acontext)
{
    arena_state* arena = arena_of (acontext);
    if (arena == nullptr)
    {
        return;
    }

    // The EE has already counted the unused part of the thread's context as
    // not allocated (Thread::dead_threads_non_alloc_bytes) but still lists the
    // thread. Waiting for more_space_lock_soh below lets this thread go
    // preemptive, and GetTotalAllocatedBytes(precise) suspending the EE then
    // would subtract that unused part a second time from the thread's context:
    // the process's total of allocated bytes would go backwards by about a
    // quantum's tail (the oracle, which holds the lock across a suspension at
    // every close, made that frequent). So the context is retired
    // first, here, in cooperative mode (no GC can run, and the context, its
    // quantum and the arena's regions belong to this thread): without
    // charging anything, an arena quantum is trimmed, and a gen0 quantum's
    // unused part becomes a free object, as the EE's own
    // fix of a dying thread's context would make it. Server GC: the arena
    // quantum is in a region of the arena's heap, a gen0 quantum in a region
    // of heap_of (alloc_ptr); a fix with for_gc_p FALSE only writes a free
    // object into the quantum (no heap field changes), which is why the EE's
    // own fix of a dying thread's context needs no lock either.
    if (acontext->alloc_ptr != 0)
    {
        if ((arena->state == arena_active) && arena_region_p (acontext->alloc_ptr))
        {
            assert (!arena->diverting);
            arena_settle_enter_quantum (arena, acontext);
            arena_heap (arena)->arena_trim_quantum (acontext->alloc_ptr, acontext->alloc_limit);
        }
        else
        {
#ifdef MULTIPLE_HEAPS
            heap_of (acontext->alloc_ptr)->fix_allocation_context (acontext, FALSE, FALSE);
#else
            fix_allocation_context (acontext, FALSE, FALSE);
#endif //MULTIPLE_HEAPS
        }
        acontext->alloc_ptr = 0;
        acontext->alloc_limit = 0;
    }

    if (arena->state != arena_closed)
    {
        assert (!arena->diverting);
        gc_heap* hp = arena_lock_heap (arena);

        // The thread's context was retired above.
        assert (acontext->alloc_ptr == 0);

        // The context is empty now, so this only folds. A scope still open
        // when its thread dies is folded.
        arena_decommit_list deferred;
        deferred.count = 0;
        hp->arena_exit_locked (arena, acontext, false, &deferred);
        leave_spin_lock (&hp->more_space_lock_soh);
        hp->arena_decommit_deferred (&deferred);
        arena_count (arena_cnt_scopes_closed, 1);
    }

#ifdef MULTIPLE_HEAPS
    if (arena->cached != nullptr)
    {
        gc_heap* hp = arena_lock_heap (arena);
        if (arena->cached != nullptr)
        {
            arena_check_cached (arena->cached, arena, "thread detach");
            hp->arena_release_region (arena->cached, arena, false);
            arena->cached = nullptr;
        }
        leave_spin_lock (&hp->more_space_lock_soh);
    }
    arena_update_busy (arena);
    assert (!arena->busy);
    arena_enter_list_lock();
#else
    enter_spin_lock_msl (&more_space_lock_soh);
    if (arena->cached != nullptr)
    {
        arena_check_cached (arena->cached, arena, "thread detach");
        arena_release_region (arena->cached, arena, false);
        arena->cached = nullptr;
    }
    arena_update_busy (arena);
    assert (!arena->busy);
#endif //MULTIPLE_HEAPS
    if (arena->prev_open != nullptr)
    {
        arena->prev_open->next_open = arena->next_open;
    }
    else
    {
        assert (arena_open_list == arena);
        arena_open_list = arena->next_open;
    }
    if (arena->next_open != nullptr)
    {
        arena->next_open->prev_open = arena->prev_open;
    }
#ifdef MULTIPLE_HEAPS
    arena_leave_list_lock();
    // The alloc heap goes back to gc_reserved_1.
    acontext->gc_reserved_1 = arena->alloc_heap;
#else
    leave_spin_lock (&more_space_lock_soh);

    acontext->gc_reserved_1 = nullptr;
#endif //MULTIPLE_HEAPS
    delete arena;
}

// Retires an allocation context that points into an arena region, the same way
// fix_allocation_context retires a gen0 context: when the context is the last
// quantum handed out from its region the region's allocated is pulled back to
// alloc_ptr, otherwise the unused tail becomes a free object. Either way every
// byte below heap_segment_allocated is a valid object afterwards.
void gc_heap::arena_trim_quantum (uint8_t* point, uint8_t* limit)
{
    heap_segment* region = region_of (point);
    assert ((region->flags & heap_segment_flags_arena) != 0);

    // A context's limit is Align (min_obj_size) short of the space it owns.
    uint8_t* quantum_end = limit + Align (min_obj_size);
    assert (quantum_end <= heap_segment_allocated (region));

    if (quantum_end == heap_segment_allocated (region))
    {
        heap_segment_allocated (region) = point;
    }
    else
    {
        make_unused_array (point, (size_t)(quantum_end - point));
    }
}

// arena is the state whose quantum the context holds (the owner's arena).
void gc_heap::arena_fix_context (arena_state* arena, alloc_context* acontext, BOOL for_gc_p, BOOL record_ac_p)
{
    uint8_t* point = acontext->alloc_ptr;
    if (point == 0)
    {
        return;
    }

    if (!for_gc_p)
    {
        // The context stays in use (heap walks, verification); only make the
        // hole parseable.
        assert (arena_region_p (point));
        make_unused_array (point, (size_t)(acontext->alloc_limit + Align (min_obj_size) - point));
        return;
    }

    if (record_ac_p)
    {
        alloc_contexts_used++;
    }
    arena_settle_enter_quantum (arena, acontext);

    arena_trim_quantum (point, acontext->alloc_limit);
    retire_allocation_context (acontext);
}

// Called for every thread context when contexts are fixed (fix_alloc_context).
// Returns true if the context was an arena context and has been fixed.
bool gc_heap::arena_fix_thread_context (alloc_context* acontext, BOOL for_gc_p)
{
    if (!arena_any_busy_p() || (acontext->alloc_ptr == 0) || !arena_region_p (acontext->alloc_ptr))
    {
        return false;
    }

    // Only the owner's context points into its arena's regions.
    arena_state* arena = arena_of (acontext);
    assert (arena != nullptr);
#ifdef MULTIPLE_HEAPS
    // Server GC: called (from GCHeap::FixAllocContext) only on the GC thread of
    // the heap the context points into, which is the arena's heap.
    gc_heap* hp = heap_of (acontext->alloc_ptr);
    assert (hp == arena->heap);
    hp->arena_fix_context (arena, acontext, for_gc_p, TRUE);
#else
    arena_fix_context (arena, acontext, for_gc_p, TRUE);
#endif //MULTIPLE_HEAPS
    return true;
}

// Gets a free basic region for an arena. get_free_region with max_generation
// encodes it as gen2/plan gen2 in the region table, so every "is it condemned"
// test of an ephemeral GC skips it, but it is not threaded onto gen2.
heap_segment* gc_heap::arena_get_new_region (arena_state* arena)
{
    // Zero-cost gating: no region may exist (or be handed out) before the
    // first Open has armed the arena barrier and published the escape table
    // (checked in every build that has asserts: Checked and Debug).
    assert (arena_safe_p);
#ifdef MULTIPLE_HEAPS
    assert (arena->heap == this);
#endif //MULTIPLE_HEAPS
    heap_segment* region = get_free_region (max_generation);
    if (region == nullptr)
    {
        return nullptr;
    }
#ifdef MULTIPLE_HEAPS
    // Counted into this heap's free-region budget at the next GC (see
    // compute_basic_region_budgets).
    arena_regions_taken++;
#endif //MULTIPLE_HEAPS

    assert (heap_segment_gen_num (region) == max_generation);
    assert ((size_t)(heap_segment_reserved (region) - get_region_start (region)) ==
            ((size_t)1 << min_segment_size_shr));
    assert ((region->flags & (heap_segment_flags_loh | heap_segment_flags_poh)) == 0);

    region->flags |= heap_segment_flags_arena;
    heap_segment_next (region) = nullptr;
    if (arena_safe_p)
    {
        // Before any object in the region exists.
        arena_set_escape_byte (region, GC_ARENA_ESC_CLEAN);
    }

    // Arena allocation does not maintain bricks, so they are all set to -1
    // here, once. Needed: a region comes off the free list with its bricks at
    // 0 (clear_region_info) and a fold puts it into gen0 as it is, while the
    // stock GC requires that no brick of gen0 is 0 once gen0_bricks_cleared is
    // set (the stock allocator keeps that per quantum, adjust_limit_clr;
    // check_gen0_bricks asserts it at every blocking GC, and breaks into the
    // debugger in a Release build). Without this loop a folded region fails
    // that check at the next GC (STRIP-NOTES (v)). -1 also makes a find_object
    // on the region, before or after the fold, walk it from heap_segment_mem.
    size_t end_brick = brick_of (heap_segment_reserved (region) - 1);
    for (size_t b = brick_of (heap_segment_mem (region)); b <= end_brick; b++)
    {
        set_brick (b, -1);
    }

    if (arena->tail != nullptr)
    {
        heap_segment_next (arena->tail) = region;
    }
    else
    {
        arena->head = region;
    }
    arena->tail = region;

    arena_count (arena_cnt_regions_acquired, 1);
    return region;
}

// Serves a gen0 allocation from the arena. more_space_lock_soh is held on
// entry. Returns true when it has released the lock: either the context now
// has space from the arena, or the scope just spilled (no free region was
// left after a GC for one, or a no-GC region started) and the context holds
// its old gen0 quantum (the caller retries the allocation, and from then on
// the scope uses the normal gen0 path), or no free region was left and it
// started a GC (arena_gc_for_region) with the context empty (the caller's
// retry comes back here). Arena allocation is not charged to the gen0 budget.
bool gc_heap::arena_try_allocate (arena_state* arena, alloc_context* acontext, size_t size,
                                  uint32_t flags, int align_const)
{
    // Fold tails are decommitted after more_space_lock_soh is released
    // (audit finding 8); this function is the caller that releases it.
    arena_decommit_list deferred;
    deferred.count = 0;

    size_t pad = Align (min_obj_size, align_const);
    size_t padded_size = size + pad;
    // Never more than arena_context_cap, so the context cannot hold a large
    // object (see arena_context_cap). An object bigger than the cap (size is
    // below loh_size_threshold here) gets exactly its own size.
    size_t quantum = min (max (allocation_quantum, (size_t)arena_quantum), arena_context_cap());

    // Background GC (arena_bgc_gate_p): no region may be handed out while one
    // is in progress, including the first region of a scope that was already
    // active with none when the background GC started (arena_on_gc_start
    // leaves an empty scope active). Such a scope spills empty here: it folds
    // nothing, and its exit is the exit of a folded scope (arena_close_empty).
    // A scope that still holds a region was not folded at the background GC's
    // start; that is fatal (and the start walk also catches it).
    if (arena_bgc_gate_p())
    {
        if (arena->head != nullptr)
        {
            arena_bgc_fatal ("active arena allocating during a background GC");
        }
        arena_take_back_gen0 (arena, acontext);
        arena->state = arena_spilled;
        // The background GC's doing, like a fold at a collection's start.
        arena->noted_collection_folds++;
        leave_spin_lock (&more_space_lock_soh);
        return true;
    }

    if (settings.pause_mode != pause_no_gc)
    {
        heap_segment* region = arena->tail;
        bool fresh_region_p = false;

        while (true)
        {
            if (region != nullptr)
            {
                uint8_t* allocated = heap_segment_allocated (region);
                uint8_t* end = heap_segment_reserved (region) - pad;

                if ((allocated <= end) && ((size_t)(end - allocated) >= padded_size))
                {
                    // Fixed rule: the first quantum in a region that has handed
                    // out nothing yet is the ordinary allocation quantum; later
                    // ones are arena_quantum. A scope that allocates little
                    // commits, and if it folds is charged (arena_fold charges
                    // committed bytes), what an ordinary thread's quantum would
                    // have cost, no more.
                    size_t region_quantum = (allocated == heap_segment_mem (region)) ?
                        min (allocation_quantum, quantum) : quantum;
                    size_t desired = (flags & GC_ALLOC_ZEROING_OPTIONAL) ? padded_size : max (padded_size, region_quantum);
                    size_t limit = min (desired, (size_t)(end - allocated));
                    // The first quantum of a region commits only itself (rule
                    // of folding (f)); every later commit is at least one
                    // quantum. Not more: a fold charges what stays committed,
                    // and with 128 KB commits a scope of about 106 KB kept a
                    // tail under commit_min_th that was charged and not given
                    // back (148 KB a fold against 112 KB; STRIP-NOTES (t)).
                    size_t commit_min = (allocated == heap_segment_mem (region)) ?
                        (size_t)OS_PAGE_SIZE : (size_t)arena_quantum;
                    if (!grow_heap_segment (region, allocated + limit, nullptr, commit_min))
                    {
                        break;
                    }

                    // No context may hold a large object (see arena_context_cap):
                    // either the context is capped below loh_size_threshold,
                    // or it is exactly this object's size (a small object whose
                    // aligned size is loh_size_threshold, as size is here when
                    // the object is 1 to Align (1) - 1 bytes below it). The
                    // stock gen0 path gives such an object the same exact
                    // context; the object fills it, so nothing else fits.
                    assert (((limit - pad) < loh_size_threshold) ||
                            ((limit == padded_size) && (size <= loh_size_threshold)));
                    heap_segment_allocated (region) = allocated + limit;
                    arena_count (arena_cnt_bytes_allocated, (int64_t)limit);

                    // Clears the memory, hands [allocated, allocated + limit) to the
                    // context and releases more_space_lock_soh.
                    adjust_limit_clr (allocated, limit, size, acontext, flags, region, align_const, 0);
                    return true;
                }

                if (fresh_region_p)
                {
                    // Cannot happen for a small object; do not loop on it.
                    break;
                }

                // The region is full: retire the context's tail into it and move on.
                arena_fix_context (arena, acontext, TRUE, FALSE);
            }

            region = arena_get_new_region (arena);
            if (region == nullptr)
            {
                // No free region. Regions of earlier folds are gen0 and go
                // back to the free list at the next GC, so start one (as an
                // ordinary gen0 allocation that finds no region does, see
                // soh_try_fit) and let the caller retry. The context is left
                // empty, so the retry comes back here (or, if the GC folded
                // the scope, takes the gen0 path); if there is still no
                // region then, the scope spills and the allocation takes the
                // ordinary gen0 path.
                // At most one such GC per other GC: after one, no scope starts
                // another until some other GC has run (arena_gc_for_region
                // records the index). When the folded regions stay live
                // (pinned, for example) a region GC frees few or none, and
                // without this every later scope would start one.
                if (!arena->region_gc_tried &&
                    ((size_t)settings.gc_index != arena_region_gc_index))
                {
                    arena->region_gc_tried = true;
                    arena_fix_context (arena, acontext, TRUE, FALSE);
                    arena_gc_for_region();
                    return true;
                }
                arena_count (arena_cnt_spills_no_region, 1);
                break;
            }
            arena->region_gc_tried = false;
            fresh_region_p = true;
        }
    }

    // Spill: fold what the scope allocated so far into gen0 and serve the rest
    // of the scope from gen0. A spilled scope must never use an arena again
    // (references from folded objects promoted later to newer arena objects
    // would have no cards). A fold needs no check: the barrier set the card
    // of every outside slot that refers into the scope (see arena_state).
    arena_fix_context (arena, acontext, TRUE, FALSE);

    bool folded_p = false;
    if (arena->state == arena_active)
    {
        heap_segment* head = arena->head;
        if ((head != nullptr) && (heap_segment_next (head) == nullptr) &&
            (heap_segment_allocated (head) == heap_segment_mem (head)))
        {
            // An empty scope is never folded (independent review of
            // 488a315573c, H3; ArenaNoGcRegion): its only region, empty
            // once the context is retired (the cached region it took at
            // enter), goes back to the free list, as at a GC's start
            // (arena_on_gc_start). Nothing is charged; nothing moved.
            arena_heap (arena)->arena_release_region (head, arena, false);
            arena->head = nullptr;
            arena->tail = nullptr;
        }
        else
        {
            size_t folded = arena_heap (arena)->arena_fold (arena, false, &deferred);
            arena_count (arena_cnt_regions_folded_spill, (int64_t)folded);
            if (folded != 0)
            {
                arena_note_close (arena, true);
            }
            folded_p = true;
        }
        arena->state = arena_spilled;
    }

    // The context is empty (retired above). With no GC since the enter it
    // takes back the gen0 span retired then; otherwise the caller's retry
    // takes the normal gen0 path for a fresh quantum.
    arena_take_back_gen0 (arena, acontext);
#ifdef MULTIPLE_HEAPS
    leave_spin_lock (&more_space_lock_soh);
    arena_heap (arena)->arena_decommit_deferred (&deferred);
    if (folded_p)
    {
        arena_heap (arena)->arena_pace_gen0();
    }
#else
    // The decommit must run before the pacing GC, which can return the
    // just-folded region to a free list (see arena_exit); release the lock,
    // decommit, then take it again for the pacing GC (audit finding 8).
    leave_spin_lock (&more_space_lock_soh);
    arena_decommit_deferred (&deferred);
    if (folded_p)
    {
        enter_spin_lock_msl (&more_space_lock_soh);
        arena_pace_gen0();
        leave_spin_lock (&more_space_lock_soh);
    }
#endif //MULTIPLE_HEAPS
    return true;
}

// Folds every region of the arena into gen0: the region gets generation 0 in
// both the heap_segment and the region table and is threaded at the front of
// gen0's region list (before ephemeral_heap_segment, where gen0 keeps its
// already allocated regions). The caller has fixed the arena context, so each
// region's allocated is the end of its last object and everything below it is
// a valid object. Outside a GC the fold is charged to this heap's gen0 budget
// (the heap that owns the regions and now holds them on its gen0 list): each
// region's committed bytes once a large unused tail has been decommitted.
// gen0 never allocates in a folded region (it is behind
// ephemeral_heap_segment), so what stays committed is held until the GC that
// condemns it. Charging only the bytes used let scopes that keep a small
// object fold a region each, thousands per budget, until no free region was
// left and no GC had come to give them back.
//
// Rule of folding: a fold may not leave a region in gen2 that holds less than
// it keeps committed. A region folded sparse (allocated under half of its
// committed bytes) is marked (heap_segment_flags_arena_sparse) and sets
// arena_sparse_fold_p, so this heap's next ephemeral GC compacts
// (decide_on_compacting, arena_sparse_rule_compacts_p) and the region's few
// survivors move out of it. The stock decision would sweep: under server GC
// folds spread over the heaps leave each heap's condemned fragmentation under
// its limit, and every folded region was promoted in place to gen1 and then
// gen2 with its committed quantum, held until a gen2 GC (measured: sixteen
// thousand such regions, 594 MB committed holding under 9 MB). A dense folded
// region is left to the stock decision: compacting it would cost pause where
// stock sweeps.
//
// A full GC is not compacted for a region marked in gen0: a sweep promotes it
// in place to gen1 only, where it keeps its mark (and gets
// heap_segment_flags_arena_sparse_gen1, arena_sparse_gen1_p), and the heap's
// next GC that condemns gen1 compacts it out. Every GC folds the scopes open
// at its start, so a server that keeps scopes open had a sparse fold before
// every full GC, and the rule compacted all of them: 14 of 14 gen2 GCs in the
// worldsim game server, 106 ms against 81 ms with 3 of 12 compacting with
// scopes off. A full GC still compacts when a marked region is in gen1 (no
// gen1 GC ran since the full GC that swept it there): its sweep would promote
// it to gen2.
size_t gc_heap::arena_fold (arena_state* arena, bool during_gc_p, arena_decommit_list* deferred)
{
    generation* gen0 = generation_of (0);
    size_t folded_regions = 0;
    size_t charged_bytes = 0;
    size_t sparse_regions = 0;

    heap_segment* region = arena->head;
    while (region != nullptr)
    {
        heap_segment* next_region = heap_segment_next (region);

        assert ((region->flags & heap_segment_flags_arena) != 0);
        assert (heap_segment_mem (region) <= heap_segment_allocated (region));
        assert (heap_segment_allocated (region) <= heap_segment_committed (region));
        assert (!heap_segment_swept_in_plan (region));
#ifdef MULTIPLE_HEAPS
        // Folded into the gen0 list of the heap that owns the region.
        assert (heap_segment_heap (region) == this);
#endif //MULTIPLE_HEAPS

        // Generation 0 is published (heap_segment and region table) before the
        // arena flag is cleared. GCHeap::WhichGeneration and IsEphemeral run
        // concurrently on other threads and test the flag before reading the
        // generation, so they see either "arena" (logically gen0) or gen0,
        // never "gen2 and not arena".
        set_region_gen_num (region, 0);
        heap_segment_plan_gen_num (region) = 0;
        VOLATILE_MEMORY_BARRIER();
        region->flags &= ~(heap_segment_flags_arena | heap_segment_flags_demoted);
        if (arena_safe_p)
        {
            // After the region table says gen0: a write barrier on another
            // thread that reads the cleared byte then reads gen0 for the
            // region, so a reference stored into an older object still gets
            // its card. The order is part of the shared memory contract
            // (STRIP-NOTES (x), arena-scopes.md): the region table is
            // published before the escape byte is cleared, and
            // arena_set_escape_byte stores the byte with release ordering
            // (VolatileStore); the barrier's escape-byte read is acquire on
            // weak-memory targets (ldarb on arm64). x64 is TSO and needs no
            // barrier instructions, but the order is kept and checked here.
            arena_count_escape (region);
            arena_set_escape_byte (region, GC_ARENA_ESC_NONE);
        }

        // The unused committed tail: given back when it is at least
        // commit_min_th (a region that came from the free list still
        // committed by its last use), charged otherwise. Arena regions commit
        // page by page (arena_try_allocate), so a small scope's tail is small
        // and costs no decommit.
        //
        // committed_after: where the region's committed end is once the tail
        // is gone. The charge and the rule of folding below both go by it. A
        // deferred decommit has not run yet, so heap_segment_committed still
        // has the tail: reading it there charged a 48 KB fold of a region
        // committed to 128 KB as 128 KB and marked it sparse, where the same
        // fold decommitted here was charged 48 KB and was dense (review of
        // f5a723a910b..a518e9550e1, finding 1). The deferred decommit leaves
        // exactly align_on_page (allocated) (decommit_heap_segment_pages_worker);
        // if the OS refuses it, the charge is short by the tail and the
        // region is not marked, which costs pacing only.
        uint8_t* committed_after = heap_segment_committed (region);
        if (!during_gc_p && !never_decommit_p &&
            ((size_t)(heap_segment_committed (region) - align_on_page (heap_segment_allocated (region))) >= (size_t)commit_min_th))
        {
            // Under more_space_lock_soh: hand the tail to the caller, which
            // runs it after releasing the lock (audit finding 8). Only an
            // overflow of the small list pays the syscall here.
            if ((deferred != nullptr) && (deferred->count < arena_decommit_list::capacity))
            {
                arena_decommit_entry& entry = deferred->entries[deferred->count++];
                entry.region = region;
                entry.new_committed = heap_segment_allocated (region);
                committed_after = align_on_page (heap_segment_allocated (region));
            }
            else
            {
                decommit_heap_segment_pages_worker (region, heap_segment_allocated (region));
                committed_after = heap_segment_committed (region);
            }
        }
        assert (committed_after >= heap_segment_allocated (region));
        charged_bytes += committed_after - heap_segment_mem (region);

        // The rule of folding (above), after the tail decommit.
        if ((size_t)(heap_segment_allocated (region) - heap_segment_mem (region)) <
            (size_t)(committed_after - heap_segment_mem (region)) / 2)
        {
            region->flags |= heap_segment_flags_arena_sparse;
            sparse_regions++;
        }

        heap_segment* prev_region = generation_tail_ro_region (gen0);
        if (prev_region != nullptr)
        {
            heap_segment_next (region) = heap_segment_next (prev_region);
            heap_segment_next (prev_region) = region;
        }
        else
        {
            heap_segment_next (region) = generation_start_segment (gen0);
            generation_start_segment (gen0) = region;
        }
        assert (heap_segment_next (region) != nullptr);

        folded_regions++;
        region = next_region;
    }

    arena->head = nullptr;
    arena->tail = nullptr;

    if (sparse_regions != 0)
    {
        arena_sparse_fold_p = true;
        arena_count (arena_cnt_sparse_folds, (int64_t)sparse_regions);
    }

    // Not inside a no-GC region: the region set gen0's budget to its own size,
    // and a charge that exhausts it makes the next allocation start a GC,
    // which ends the region early (should_proceed_with_gc). A fold allocates
    // nothing new, so the charge is pacing only, and nothing an arena does may
    // start a GC or end a no-GC region early (independent review of
    // 488a315573c, H3). settings.pause_mode is read under more_space_lock_soh
    // here; EndNoGCRegion can change it concurrently, and either outcome is
    // sound (a missed charge only delays pacing).
    if (!during_gc_p && (settings.pause_mode != pause_no_gc))
    {
        dd_new_allocation (dynamic_data_of (0)) -= (ptrdiff_t)charged_bytes;
    }

    return folded_regions;
}

// Runs the tails arena_fold recorded while more_space_lock_soh was held. The
// caller released it first (audit finding 8); the folded regions are on a
// generation list nobody allocates from, and the thread is still in
// cooperative mode, so no GC can run between the fold and these decommits.
void gc_heap::arena_decommit_deferred (arena_decommit_list* deferred)
{
    for (int i = 0; i < deferred->count; i++)
    {
        arena_decommit_entry& entry = deferred->entries[i];
        decommit_heap_segment_pages_worker (entry.region, entry.new_committed);
    }
    deferred->count = 0;
}

// The rule of folding's part of decide_on_compacting (see arena_fold): a GC
// that would sweep a sparse folded region into gen2, or that condemns a
// region marked in gen0 and is not a full GC, compacts this heap. A full GC
// sweeps a region marked in gen0 into gen1 only, and arena_check_sparse_left
// keeps its mark there.
bool gc_heap::arena_sparse_rule_compacts_p (int condemned_gen_number)
{
    if (arena_sparse_gen1_p && (condemned_gen_number >= 1))
    {
        return true;
    }
    return (arena_sparse_fold_p && (condemned_gen_number < max_generation));
}

#ifdef MULTIPLE_HEAPS
// The rule of folding's flags (see arena_fold) are per heap, and server GC
// moves generations' regions between heaps: equalize_promoted_bytes after
// every mark phase (condemned regions), and change_heap_count (the
// generations of heaps going idle, then equalize_promoted_bytes). A marked
// region on a heap whose flags are clear was neither compacted
// (arena_sparse_rule_compacts_p) nor skipped as a destination
// (arena_plan_leave_sparse_dest) nor checked (arena_check_sparse_left), and
// was promoted in place. Sets the flags from the regions' marks on the first
// heaps_after heaps and clears them on the rest. Between GCs, and before a
// plan phase, a marked region is in gen0, or in gen1 with
// heap_segment_flags_arena_sparse_gen1 (arena_check_sparse_left); one in gen1
// without it gets it, so the heap's next GC that condemns gen1 compacts it
// out. Walks gen0 and gen1 only if some heap had a flag set.
void gc_heap::arena_sparse_flags_rehome (int heaps_before, int heaps_after)
{
    bool any_p = false;
    for (int i = 0; i < max (heaps_before, heaps_after); i++)
    {
        gc_heap* hp = g_heaps[i];
        any_p = any_p || hp->arena_sparse_fold_p || hp->arena_sparse_gen1_p;
        hp->arena_sparse_fold_p = false;
        hp->arena_sparse_gen1_p = false;
    }
    if (!any_p)
    {
        return;
    }

    for (int i = 0; i < heaps_after; i++)
    {
        gc_heap* hp = g_heaps[i];
        for (int gen_number = 0; gen_number <= 1; gen_number++)
        {
            for (heap_segment* region = heap_segment_rw (generation_start_segment (hp->generation_of (gen_number)));
                 region != nullptr; region = heap_segment_next (region))
            {
                if ((region->flags & heap_segment_flags_arena_sparse) == 0)
                {
                    continue;
                }
                if (gen_number == 0)
                {
                    hp->arena_sparse_fold_p = true;
                }
                else
                {
                    region->flags |= heap_segment_flags_arena_sparse_gen1;
                    hp->arena_sparse_gen1_p = true;
                }
            }
        }
    }
}
#endif //MULTIPLE_HEAPS

// The rule of folding's part of the plan phase (see arena_fold): a compaction
// does not use a sparse folded region as a destination, so the region empties
// and is freed instead of holding other survivors in gen1 or gen2 (a deferred
// compaction runs once the scope's data has died, and the first region of a
// generation was the destination of all its survivors). Called by
// allocate_in_condemned_generations when gen's allocation region is the
// marked region and nothing is planned in it yet; old_loc is the plug being
// planned. A compaction slides survivors toward the front of the walk, so a
// destination must not be ahead of the region being planned:
//   - the planned plug is past the region (old_loc outside it): the region's
//     own survivors are all planned, elsewhere. Without pinned survivors it
//     is planned empty, like process_remaining_regions's empty regions, and
//     the allocation region moves to the next region.
//   - the plug is in the region: an empty free region is linked in front of
//     it and becomes the allocation region; nothing of it is ahead of any
//     plug. When that one fills, the region is reached again.
// A region with pinned survivors stays the destination (stock): its pins stay
// in place and the pinned plug queue walks it. So does one where no free
// region is left.
bool gc_heap::arena_plan_leave_sparse_dest (generation* gen, heap_segment* region, uint8_t* old_loc)
{
    assert ((region->flags & heap_segment_flags_arena_sparse) != 0);
    assert (!heap_segment_swept_in_plan (region));
    assert (generation_allocation_pointer (gen) == heap_segment_mem (region));
    const int gen_num = heap_segment_gen_num (region);
    assert (gen_num < max_generation);

    if (in_range_for_segment (old_loc, region))
    {
        // Pins the plan phase has reached so far; its pinned_survived is
        // only set once the region has been planned.
        if (!pinned_plug_que_empty_p () && in_range_for_segment (pinned_plug (oldest_pin ()), region))
        {
            return false;
        }

        heap_segment* fresh = get_free_region (gen_num);
        if (fresh == nullptr)
        {
            return false;
        }

        generation* owner = generation_of (gen_num);
        assert (generation_tail_ro_region (owner) == nullptr);
        heap_segment* prev = nullptr;
        for (heap_segment* r = generation_start_segment (owner); r != region; r = heap_segment_next (r))
        {
            assert (r != nullptr);
            prev = r;
        }
        if (prev != nullptr)
        {
            heap_segment_next (prev) = fresh;
        }
        else
        {
            generation_start_segment (owner) = fresh;
        }
        heap_segment_next (fresh) = region;
        // Read by process_remaining_regions if it is the last destination.
        heap_segment_pinned_survived (fresh) = 0;
        regions_per_gen[gen_num]++;
        arena_count (arena_cnt_sparse_dest_fresh, 1);
        dprintf (REGIONS_LOG, ("h%d arena: fresh dest %p in front of sparse %p (gen%d)",
            heap_number, heap_segment_mem (fresh), heap_segment_mem (region), gen_num));
        init_alloc_info (gen, fresh);
        set_allocator_next_pin (gen);
        return true;
    }

    if (heap_segment_pinned_survived (region) != 0)
    {
        return false;
    }

    heap_segment_plan_allocated (region) = heap_segment_mem (region);
    set_region_plan_gen_num (region, 0);
    arena_plan_skipped_regions++;
    arena_count (arena_cnt_sparse_dest_skips, 1);

    heap_segment* next_region = heap_segment_next (region);
    if (next_region == nullptr)
    {
        // The planned plug is past the region: there is a younger generation.
        assert (gen_num > 0);
        next_region = generation_start_segment (generation_of (gen_num - 1));
    }
    dprintf (REGIONS_LOG, ("h%d arena: sparse %p planned empty, dest -> %p",
        heap_number, heap_segment_mem (region), heap_segment_mem (next_region)));
    init_alloc_info (gen, next_region);
    set_allocator_next_pin (gen);
    return true;
}

// After this heap's plan phase (its generations are final for this GC, the EE
// is suspended). A marked region (folded sparse, see arena_fold):
//   - in gen0 keeps its mark and sets arena_sparse_fold_p;
//   - in gen1 keeps its mark and sets arena_sparse_gen1_p if this GC swept
//     (a full GC's sweep promoted it from gen0; a special sweep left it in
//     gen1) or did not condemn gen1 (a gen0 GC, and the region was marked in
//     gen1 before it);
//   - otherwise has left gen0 or gen1 through a compaction (or is in gen2) and
//     loses its mark. Still sparse, it breaks the rule of folding unless it is
//     the last region a compaction filled with survivors: counted (80, and the
//     most in one heap in one GC, 81).
// Walks this heap's SOH regions only after a GC that found a flag set.
void gc_heap::arena_check_sparse_left ()
{
    if (!arena_sparse_fold_p && !arena_sparse_gen1_p)
    {
        return;
    }

    arena_sparse_fold_p = false;
    arena_sparse_gen1_p = false;
    const bool swept_p = !settings.compaction;
    const bool gen1_condemned_p = (settings.condemned_generation >= 1);
    int64_t left = 0;
    for (int gen_number = 0; gen_number <= max_generation; gen_number++)
    {
        for (heap_segment* region = generation_start_segment (generation_of (gen_number));
             region != nullptr; region = heap_segment_next (region))
        {
            if ((region->flags & heap_segment_flags_arena_sparse) == 0)
            {
                assert ((region->flags & heap_segment_flags_arena_sparse_gen1) == 0);
                continue;
            }
            if (gen_number == 0)
            {
                // A GC that swept gen0 without promotion (or a special sweep),
                // or a compaction that demoted the region.
                region->flags &= ~heap_segment_flags_arena_sparse_gen1;
                arena_sparse_fold_p = true;
                continue;
            }
            if ((gen_number == 1) &&
                (swept_p || (!gen1_condemned_p && ((region->flags & heap_segment_flags_arena_sparse_gen1) != 0))))
            {
                region->flags |= heap_segment_flags_arena_sparse_gen1;
                arena_sparse_gen1_p = true;
                continue;
            }
            region->flags &= ~(heap_segment_flags_arena_sparse | heap_segment_flags_arena_sparse_gen1);
            if ((size_t)(heap_segment_allocated (region) - heap_segment_mem (region)) <
                (size_t)(heap_segment_committed (region) - heap_segment_mem (region)) / 2)
            {
                left++;
            }
        }
    }

    if (left != 0)
    {
        arena_count (arena_cnt_sparse_left_older, left);
        int64_t seen = arena_counters[arena_cnt_sparse_left_older_max];
        while ((left > seen) &&
               (Interlocked::CompareExchange (&arena_counters[arena_cnt_sparse_left_older_max], left, seen) != seen))
        {
            seen = arena_counters[arena_cnt_sparse_left_older_max];
        }
    }
}

// A finalizable object must not be allocated in an arena (the finalization
// queue is segmented by generation), nor is GC stress's own string. For that
// one allocation the arena quantum is trimmed (its unused part goes back to
// the region, as at a reset) and diverting sends the empty context to the
// gen0 path, which gives it a gen0 quantum. At the end that gen0 quantum is
// retired, so the scope's next allocation takes the arena slow path again.
// Nothing is parked: a GC during the allocation sees only the context. Owning
// thread, cooperative mode, no lock (the trim touches only the owner's region
// and context).
arena_state* gc_heap::arena_begin_divert (alloc_context* acontext)
{
    arena_state* arena = arena_of (acontext);
    if ((arena == nullptr) || (arena->state != arena_active) || arena->diverting)
    {
        return nullptr;
    }

    uint8_t* point = acontext->alloc_ptr;
    arena_settle_enter_quantum (arena, acontext);
    if (point != 0)
    {
        assert (arena_region_p (point));
        size_t unused_bytes = acontext->alloc_limit - point;
        acontext->alloc_bytes -= unused_bytes;
        Interlocked::ExchangeAdd64 (&arena_unlocked_alloc_bytes, -(int64_t)unused_bytes);
        arena_heap (arena)->arena_trim_quantum (point, acontext->alloc_limit);
        acontext->alloc_ptr = 0;
        acontext->alloc_limit = 0;
    }
    arena_take_back_gen0 (arena, acontext);
    arena->diverting = true;

    arena_count (arena_cnt_finalizable_diverted, 1);
    return arena;
}

void gc_heap::arena_end_divert (alloc_context* acontext, arena_state* arena)
{
    assert (arena->diverting);
    arena->diverting = false;

    // A GC during the allocation may have folded the scope (spilled): it
    // allocates from gen0 from now on and keeps the quantum.
    if (arena->state == arena_active)
    {
        arena_retire_gen0_quantum (arena, acontext);
    }
}

// T4: the scope's first quantum, handed out at enter in the cached region it
// just took, so the first allocation does not take the slow path. Exactly what
// arena_try_allocate would hand out first in that region (the first quantum of
// a region that has handed out nothing is the ordinary allocation quantum),
// cleared the way adjust_limit_clr clears it. Without a lock: the owning
// thread in cooperative mode, the region its own (I1 of arena_state::cached),
// and the bytes go to the process total through arena_unlocked_alloc_bytes.
// The diagnostic-only per-heap allocation figures that update_alloc_info keeps
// under the lock (allocated_since_last_gc, the allocation tick) get them later
// (arena_settle_enter_quantum). When the region is not committed that far, the
// context stays empty and the first allocation takes the slow path, which
// commits.
void gc_heap::arena_hand_first_quantum (arena_state* arena, alloc_context* acontext)
{
    // Armed before the first region exists (see arena_get_new_region).
    assert (arena_safe_p);
#ifdef MULTIPLE_HEAPS
    assert (arena->heap == this);
#endif //MULTIPLE_HEAPS
    heap_segment* region = arena->head;
    assert ((region != nullptr) && (heap_segment_next (region) == nullptr));
    assert (acontext->alloc_ptr == 0);
    assert (arena->enter_quantum_start == nullptr);
    if (settings.pause_mode == pause_no_gc)
    {
        return;
    }
    // The allocation tick (see arena_settle_enter_quantum): with a tick's
    // worth of bytes waiting, this scope's first allocation takes the slow
    // path, which reports them.
    if (arena->tick_pending >= etw_allocation_tick)
    {
        return;
    }

    size_t pad = Align (min_obj_size);
    size_t quantum = min (max (allocation_quantum, (size_t)arena_quantum), arena_context_cap());
    size_t limit = min (allocation_quantum, quantum);
    uint8_t* start = heap_segment_mem (region);
    assert (heap_segment_allocated (region) == start);
    if ((start + limit > heap_segment_committed (region)) || (start + limit > heap_segment_reserved (region) - pad))
    {
        return;
    }
    assert ((limit - pad) < loh_size_threshold);

    heap_segment_allocated (region) = start + limit;

    // As adjust_limit_clr: clear [start - plug_skew, start + limit - plug_skew),
    // of which only the part below heap_segment_used can be dirty.
    uint8_t* clear_start = start - plug_skew;
    uint8_t* clear_limit = start + limit - plug_skew;
    uint8_t* used = heap_segment_used (region);
    if (clear_limit > used)
    {
        heap_segment_used (region) = clear_limit;
        clear_limit = used;
    }
    if (clear_start < clear_limit)
    {
        memclr (clear_start, (size_t)(clear_limit - clear_start));
    }

    acontext->alloc_ptr = start;
    acontext->alloc_limit = start + limit - pad;
    size_t added_bytes = limit - pad;
    acontext->alloc_bytes += added_bytes;
    Interlocked::ExchangeAdd64 (&arena_unlocked_alloc_bytes, (int64_t)added_bytes);
    arena->enter_quantum_start = start;
    arena->enter_quantum_bytes = added_bytes;
    arena_count (arena_cnt_bytes_allocated, (int64_t)limit);
    arena_count (arena_cnt_enter_quanta, 1);
}

// The allocation tick and the first quantum handed out at enter. The per-heap
// allocation figures (allocated_since_last_gc and the running amount behind
// GCAllocationTick, update_alloc_info) are kept under more_space_lock_soh by
// the allocation slow path, which a scope that stays within its first quantum
// never takes. So the bytes of such quanta are carried in the thread's state
// (tick_pending, owning thread only) and join the figures of the heap whose
// lock the thread next holds on a gen0 slow path (try_allocate_more_space);
// the allocation made there fires the tick, with its own type, as stock does.
// A quantum the scope outgrew counts whole there, as stock counts quanta. One
// the scope stayed within counts what was used of it, here, wherever the
// context leaves the quantum without a slow path: at a reset, a fold, a GC's
// fix of the context, a divert and thread detach. Once a tick's worth is
// waiting, the next enter hands out no quantum (arena_hand_first_quantum), so
// a thread whose scopes never leave their first quantum still reports every
// etw_allocation_tick bytes, through one slow path. What is still waiting
// when the thread dies (under one tick) is dropped. Owning thread in
// cooperative mode, or the EE suspended.
void gc_heap::arena_settle_enter_quantum (arena_state* arena, alloc_context* acontext)
{
    uint8_t* start = arena->enter_quantum_start;
    if (start == nullptr)
    {
        return;
    }
    arena->enter_quantum_start = nullptr;
    uint8_t* point = acontext->alloc_ptr;
    // The context is still in that quantum: nothing else settles it.
    if ((point < start) || (point > start + arena->enter_quantum_bytes))
    {
        fprintf (stderr, "ARENA FATAL: state %p: the context (%p) left the first quantum at %p (%zu bytes) unaccounted\n",
                 arena, point, start, arena->enter_quantum_bytes);
        fflush (stderr);
        FATAL_GC_ERROR();
    }
    arena->tick_pending += (size_t)(point - start);
}

// more_space_lock_soh of this heap is held.
void gc_heap::arena_report_tick_pending (arena_state* arena)
{
    size_t pending = arena->tick_pending;
    arena->tick_pending = 0;
    allocated_since_last_gc[gc_oh_num::soh] += pending;
    etw_allocation_running_amount[gc_oh_num::soh] += pending;
}

// Retires the owning thread's gen0 quantum without a lock (at enter, and at
// the end of a divert): its unused part becomes a free object, as the EE's
// own fix of a dying thread's context makes it, and the unused bytes come off
// the thread's and the process's allocated bytes (the total through
// arena_unlocked_alloc_bytes, which changes without a lock). The gen0 budget
// charged when the quantum was handed out is not given back, as at a dying
// thread's fix. Owning thread, cooperative mode: no GC runs meanwhile, and the
// quantum is the thread's alone.
void gc_heap::arena_retire_gen0_quantum (arena_state* arena, alloc_context* acontext)
{
    uint8_t* point = acontext->alloc_ptr;
    arena->gen0_hole_ptr = nullptr;
    if (point == 0)
    {
        return;
    }
    assert (!arena_region_p (point));
    size_t unused_bytes = acontext->alloc_limit - point;
    acontext->alloc_bytes -= unused_bytes;
    Interlocked::ExchangeAdd64 (&arena_unlocked_alloc_bytes, -(int64_t)unused_bytes);
#ifdef MULTIPLE_HEAPS
    heap_of (point)->make_unused_array (point, unused_bytes + Align (min_obj_size));
#else
    make_unused_array (point, unused_bytes + Align (min_obj_size));
#endif //MULTIPLE_HEAPS
    arena->gen0_hole_ptr = point;
    arena->gen0_hole_limit = acontext->alloc_limit;
    arena->gen0_hole_gc_index = (size_t)settings.gc_index;
    acontext->alloc_ptr = 0;
    acontext->alloc_limit = 0;
}

// Gives the owning thread's empty context back the gen0 span retired by
// arena_retire_gen0_quantum, if no GC has run since (settings.gc_index
// unchanged): the free object is undone (clear_unused_array, as an allocator
// reusing a free span does) and the unused bytes go back on the thread's and
// the process's allocated bytes. Without this every scope would cost a fresh
// gen0 quantum whenever its thread allocates between scopes (measured at
// a9af120cd11: ArenaFoldPinned's after phase went from 6-10 gen0 GCs to
// 180-246). After a GC the span was garbage to that GC and the hint is
// dropped. Owning thread, cooperative mode: settings.gc_index changes only
// with the EE suspended.
void gc_heap::arena_take_back_gen0 (arena_state* arena, alloc_context* acontext)
{
    uint8_t* point = arena->gen0_hole_ptr;
    arena->gen0_hole_ptr = nullptr;
    if ((point == nullptr) || (acontext->alloc_ptr != 0) ||
        (arena->gen0_hole_gc_index != (size_t)settings.gc_index))
    {
        return;
    }
    uint8_t* limit = arena->gen0_hole_limit;
    size_t unused_bytes = limit - point;
#ifdef MULTIPLE_HEAPS
    heap_of (point)->clear_unused_array (point, unused_bytes + Align (min_obj_size));
#else
    clear_unused_array (point, unused_bytes + Align (min_obj_size));
#endif //MULTIPLE_HEAPS
#ifdef VERIFY_HEAP
    // With heap verification on, a free object's contents are filled with
    // 0xcc when it is made (CObjectHeader::SetFree), and clear_unused_array
    // undoes only the header. The span goes back into a context, whose memory
    // must read zero: clear it, as repair_allocation_contexts does for a
    // context that verification turned into a free object. Without this every
    // object the thread then allocated there had 0xcc in its header and
    // fields (Checked: the allocation assert HasEmptySyncBlockInfo).
    if (GCConfig::GetHeapVerifyLevel() & GCConfig::HEAPVERIFY_GC)
    {
        memclr (point - plug_skew, unused_bytes + Align (min_obj_size));
    }
#endif //VERIFY_HEAP
    acontext->alloc_ptr = point;
    acontext->alloc_limit = limit;
    acontext->alloc_bytes += unused_bytes;
    Interlocked::ExchangeAdd64 (&arena_unlocked_alloc_bytes, (int64_t)unused_bytes);
}

// A broken background GC rule stops the process in every build, after one line
// on stderr that the tests match (ArenaBgc.cs). P1: the rules below protect
// reachable objects from being freed; a rule that fails must not be a debug
// assert (P1: stop in every build).
void gc_heap::arena_bgc_fatal (const char* what)
{
    fprintf (stderr, "ARENA BGC FATAL: %s (GC %zu)\n", what, (size_t)settings.gc_index);
    fflush (stderr);
    FATAL_GC_ERROR();
}

// Background GC (stage 2a): called once the background GC is confirmed
// (collect.cpp, do_concurrent_p), with the EE suspended and, under server GC,
// in the joined section, after every open scope was folded and every cached
// region released at this GC's start (arena_on_gc_start) and before the
// write-watch barrier goes on. From here to arena_bgc_end no arena region
// exists or is created: enters are inert (arena_enter) and a region hand-out
// spills the scope (arena_try_allocate).
void gc_heap::arena_bgc_start ()
{
    // No arena object may exist from here through the end of the background
    // GC (P1: the concurrent mark and sweep never treat arena objects as
    // roots, and a region on no generation list would be invisible to them).
    // Every open scope was folded (spilled) or is empty, and every cached
    // region was released at this GC's start (arena_on_gc_start, condemned
    // generation 2). An empty active scope is allowed: it holds no region; its
    // first allocation during the background GC spills it (arena_try_allocate
    // checks arena_bgc_gate_p before handing out a region).
    for (arena_state* arena = arena_open_list; arena != nullptr; arena = arena->next_open)
    {
#ifdef MULTIPLE_HEAPS
        assert (arena->heap->heap_number < n_heaps);
#endif //MULTIPLE_HEAPS
        bool empty_active_p = (arena->state == arena_active) && (arena->head == nullptr);
        if (((arena->state != arena_closed) && (arena->state != arena_spilled) && !empty_active_p) ||
            (arena->cached != nullptr) || (arena->head != nullptr))
        {
            fprintf (stderr, "ARENA BGC: state %p state %d cached %p head %p\n",
                (void*)arena, (int)arena->state, (void*)arena->cached, (void*)arena->head);
            arena_bgc_fatal ("open arena at a background GC start");
        }
    }
    // The scopes folded at this background GC's start: those its own start
    // pass folded, counted there. (They used to be recognised here by a mark,
    // the collection index the pass read from settings.gc_index, which a
    // background GC's foreground collections set back: review of
    // f5a723a910b..a518e9550e1, finding 3.) The pre-GC gen1 a background GC
    // can run first does not go through the start pass, so the count is still
    // this collection's.
    if (arena_scopes_folded_at_gc_start != 0)
    {
        arena_count (arena_cnt_bgc_folded_scopes, (int64_t)arena_scopes_folded_at_gc_start);
        arena_scopes_folded_at_gc_start = 0;
    }

    arena_bgc_p = true;

    // This branch has no on-demand arming: the arena flavour is installed once
    // at startup (arena_initialize_escape_table -> NeedDifferentWriteBarrier).
    // The background GC's write-watch switch (EnableForGCHeap, next) maps it to
    // WRITE_WATCH_BIT; count the switch for the handshake test. The check that
    // it really happened is after the switch (collect.cpp).
    if (arena_safe_p && arena_barrier_installed_p)
    {
        arena_count (arena_cnt_bgc_barrier_switches, 1);
    }
}

// Background GC: called when the background GC has fully ended
// (background.cpp, under gc_lock, after gc_background_running is FALSE, so an
// enter that reads the gate clear also reads gc_background_running clear).
void gc_heap::arena_bgc_end ()
{
#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    // No scope may open before the arena flavour is back: the final mark's
    // SwitchToNonWriteWatchBarrier restores it long before this point. A
    // failure here would let the next enter open a scope whose stores the
    // write-watch barrier does not record.
    if (arena_safe_p && !arena_barrier_installed_p)
    {
        arena_bgc_fatal ("arena write barrier not restored at a background GC end");
    }
#endif //FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    arena_bgc_p = false;
}

// The EE's fact, published by WriteBarrierManager::ChangeWriteBarrierTo on
// every change of the JIT write barrier (always with the runtime suspended).
void gc_heap::arena_note_barrier_flavour (bool arena_flavour_p)
{
    arena_barrier_installed_p = arena_flavour_p;
}

// The fatal checks on an enter that is about to return true (both paths of
// arena_enter; no GC can run between the check and the return). P1: a scope
// opened during a background GC could hold an object the concurrent mark and
// sweep never see; a scope opened without the arena flavour records no escape,
// so a reachable object could be reset at close.
void gc_heap::arena_check_enter_ok ()
{
    if (!arena_safe_p)
    {
        return;
    }
#ifdef BACKGROUND_GC
    if (background_running_p() || arena_bgc_gate_p())
    {
        arena_bgc_fatal ("scope entered during a background GC");
    }
#endif //BACKGROUND_GC
    if (!arena_barrier_installed_p)
    {
        arena_bgc_fatal ("scope entered with the arena write barrier not installed");
    }
}

// Called with the EE suspended once the condemned generation is final, after
// fix_allocation_contexts has retired every thread's context, and before the GC proper looks at any region list.
//
// Every GC, of any generation and however it started, folds every open scope
// that holds objects into gen0 before it marks, and the scope then allocates
// from gen0 until it closes (it is spilled). So no arena region is ever left
// in place across a GC: nothing in the GC has to treat arena objects as roots
// or keep handles to them young, and the GC sees only ordinary gen0 objects.
// Nothing a scope allocated before a GC is ever reset. A scope open across a
// GC brought no benefit and cost a fold, but the fold is the collection's
// doing, not a wrong hint: the wrong-hint bound does not record it (see
// arena_note_close), and the scope's close records nothing.
void gc_heap::arena_on_gc_start()
{
    bool full_gc_p = (settings.condemned_generation == max_generation);
    // The scopes this pass folds are counted as it folds them
    // (arena_scopes_folded_at_gc_start): if this collection turns out to be a
    // background GC, its start reports exactly that number (arena_bgc_start,
    // counter 87). The callers set the count to 0 before every collection,
    // whether or not this pass runs, and the pass runs once, on one thread.

    for (arena_state* arena = arena_open_list; arena != nullptr; arena = arena->next_open)
    {
#ifdef MULTIPLE_HEAPS
        // Each heap's GC thread walks the open arenas of its heap, so every
        // arena must be on a heap in service.
        assert (arena->heap->heap_number < n_heaps);
#endif //MULTIPLE_HEAPS

        // An idle cached region is empty. A blocking gen2 GC
        // gives it back to the free list, and so does any GC when its thread
        // has not entered a scope since the previous GC.
        if ((arena->cached != nullptr) && (full_gc_p || !arena->entered_since_gc))
        {
            arena_check_cached (arena->cached, arena, "GC start");
            arena_heap (arena)->arena_release_region (arena->cached, arena, true);
            arena->cached = nullptr;
            arena_update_busy (arena);
        }
        arena->entered_since_gc = false;

        if (arena->state != arena_active)
        {
            continue;
        }

        bool escaped_p = arena_escaped_p (arena);
        // A GC never spills a scope that holds no object: there is nothing to
        // fold and no escape byte, so it stays active and gets a region from
        // its next allocation. Spilled, it would allocate in gen0 for the rest
        // of its life. Measured before this: every gen2 GC of a 16-thread loop
        // spilled about 1.8 scopes that had entered and not yet allocated
        // (half of them waiting for more_space_lock_soh in the allocation slow
        // path). A scope that took its thread's cached region at enter and has
        // not allocated holds that region empty (the contexts are retired, so
        // allocated is the end of its objects): it goes back to the free list,
        // as an idle cached region does at a blocking gen2 GC, so no arena
        // region stays in place across a GC.
        if ((arena->head != nullptr) &&
            (heap_segment_next (arena->head) == nullptr) &&
            (heap_segment_allocated (arena->head) == heap_segment_mem (arena->head)))
        {
            assert (!escaped_p);
            arena_heap (arena)->arena_release_region (arena->head, arena, true);
            arena->head = nullptr;
            arena->tail = nullptr;
        }
        if (arena->head != nullptr)
        {
            if (escaped_p)
            {
                arena_count (arena_cnt_safe_escaped_gc_folds, 1);
            }

            // GC start: no decommit at all in this path (during_gc_p).
            size_t folded = arena_heap (arena)->arena_fold (arena, true, nullptr);
            arena_count (arena_cnt_regions_folded_gc, (int64_t)folded);
            // Not a wrong hint (see arena_note_close): counted for the thread,
            // not recorded in its history.
            arena->noted_collection_folds++;
            arena_scopes_folded_at_gc_start++;
            arena->state = arena_spilled;
        }
    }
}

#ifdef ARENA_CHECKER
// Oracle (GCArenaVerifyClose): with the EE suspended, looks for any reference
// into a scope that is about to be reset (heap, every thread's stack roots,
// handles, sync block entries). Each one is an escape the escape tracking or
// the close check missed (see arena_state in gcpriv.h).

bool gc_heap::arena_owns_p (arena_state* arena, uint8_t* o)
{
    // A plain range check: the reuse oracle also passes interior stack roots,
    // which may point anywhere (for example into the stack), and
    // is_in_heap_range asserts on those.
    if ((o == nullptr) || (o < g_gc_lowest_address) || (o >= g_gc_highest_address))
    {
        return false;
    }

    heap_segment* region = region_of (o);
    if ((region->flags & heap_segment_flags_arena) == 0)
    {
        return false;
    }

    for (heap_segment* r = arena->head; r != nullptr; r = heap_segment_next (r))
    {
        if (r == region)
        {
            return true;
        }
    }

    return false;
}

// Counting mode (GCArenaVerifyClose=2) checks every slot, sets the card of
// each one that refers into the arena (the scope is then folded, so such a
// slot is an older-to-gen0 reference the write barrier did not record), and
// records the violation; mode 1 terminates at the first one.
bool gc_heap::arena_check_region_objects (heap_segment* region, int align_const, arena_state* arena)
{
    bool found_p = false;
    uint8_t* o = heap_segment_mem (region);
    uint8_t* end = heap_segment_allocated (region);

    while (o < end)
    {
        size_t s = size (o);
        assert (s >= Align (min_obj_size, align_const));

        if (contain_pointers (o))
        {
            go_through_object_nostart (method_table (o), o, s, poo,
            {
                uint8_t* child = *poo;
                if (arena_owns_p (arena, child))
                {
                    // No 'continue' here: the macro advances poo after this body.
                    if (arena_note_violation (arena_violation_heap))
                    {
                        set_card (card_of ((uint8_t*)poo));
                        found_p = true;
                    }
                    else
                    {
                        fprintf (stderr,
                            "ARENA SAFE RESET MISS heap: object %p (method table %p) slot %p refers to %p in an arena scope with no recorded escape that is being reset\n",
                            (void*)o, (void*)method_table (o), (void*)poo, (void*)child);
                        fflush (stderr);
                        FATAL_GC_ERROR();
                    }
                }
            });
        }

        o += Align (s, align_const);
    }

    return found_p;
}

// Walks every heap object that is not in the arena (gen0, gen1, gen2, LOH and
// POH regions and the regions of every other open arena) for references into
// the arena. The EE is suspended and every allocation context is fixed.
// Frozen (read-only) segments are skipped: their objects cannot refer to the
// GC heap's arenas.
void gc_heap::arena_check_heap (arena_state* arena)
{
#ifdef MULTIPLE_HEAPS
    // Every heap in service (a heap count change moves the regions of the
    // retiring heaps to heaps in service).
    for (int i = 0; i < n_heaps; i++)
    {
        gc_heap* hp = g_heaps[i];
#else
    {
        gc_heap* hp = __this;
#endif //MULTIPLE_HEAPS
        for (int gen_number = 0; gen_number < total_generation_count; gen_number++)
        {
            int align_const = get_alignment_constant (gen_number <= max_generation);
            for (heap_segment* region = generation_start_segment (hp->generation_of (gen_number));
                 region != nullptr;
                 region = heap_segment_next (region))
            {
                if (!heap_segment_read_only_p (region))
                {
                    hp->arena_check_region_objects (region, align_const, arena);
                }
            }
        }
    }

    for (arena_state* other = arena_open_list; other != nullptr; other = other->next_open)
    {
        if (other == arena)
        {
            continue;
        }

        for (heap_segment* region = other->head; region != nullptr; region = heap_segment_next (region))
        {
            arena_heap (other)->arena_check_region_objects (region, get_alignment_constant (TRUE), arena);
        }
    }

    arena_count (arena_cnt_verify_checks, 1);
}

// Suspends the EE the same way a GC does (holding the gc lock, with gc_started
// set so that allocating threads wait) without doing a GC. Called on the owning
// thread in cooperative mode holding more_space_lock_soh, so the locks are
// taken in the order an allocation-triggered GC takes them (trigger_gc_for_alloc
// holds the allocation lock and GarbageCollectGeneration takes the gc lock).
// While this thread waits for the gc lock another thread's GC may run (GCs not
// triggered by allocation do not take the allocation lock); callers re-check
// the arena's state afterwards.
void gc_heap::arena_verify_suspend()
{
    enter_spin_lock (&gc_lock);
#ifdef MULTIPLE_HEAPS
    for (int i = 0; i < n_heaps; i++)
    {
        g_heaps[i]->reset_gc_done();
    }
#else
    reset_gc_done();
#endif //MULTIPLE_HEAPS
    gc_started = TRUE;
    // Read by allocate_more_space (a large object retry caused by this
    // suspension is not counted toward the hard limit's retry cap); counted
    // again at the restart.
    arena_verify_suspensions++;

    bool cooperative_mode = enable_preemptive();
    GCToEEInterface::SuspendEE (SUSPEND_FOR_GC);
    disable_preemptive (cooperative_mode);
}

// Checks a closing scope for references into it. The EE is suspended by
// arena_verify_suspend. A GC that ran while this thread waited for the lock
// may have folded the arena already. Returns true when counting mode found a
// violation (the caller then folds instead of resetting); mode 1 never
// returns after one.
//
// checked_reset_p: the close was decided to reset this scope. A root of the
// closing thread that the strict check finds referring into the scope is then
// a miss of the close check: mode 1 terminates with ARENA SAFE RESET MISS,
// counting mode counts it in counter 52 (not 37 to 41) and returns true so
// the scope is folded. Other kinds are reported as usual.
bool gc_heap::arena_verify_suspended (arena_state* arena, bool checked_reset_p)
{
    bool violated_p = false;
    if (arena->state == arena_active)
    {
#ifdef MULTIPLE_HEAPS
        // Each heap fixes the contexts in its own regions.
        for (int i = 0; i < n_heaps; i++)
        {
            g_heaps[i]->fix_allocation_contexts (FALSE);
        }
#else
        fix_allocation_contexts (FALSE);
#endif //MULTIPLE_HEAPS
        arena_check_heap (arena);
        // Attribution mode runs every check to find every reference.
        if (arena_verify_found == arena_violation_none)
        {
            arena_verify_check_thread = checked_reset_p ? GCToEEInterface::GetThread() : nullptr;
            arena_verify_miss_p = false;
            arena_check_strict (arena);
            arena_verify_check_thread = nullptr;
        }
#ifdef MULTIPLE_HEAPS
        for (int i = 0; i < n_heaps; i++)
        {
            g_heaps[i]->repair_allocation_contexts (TRUE);
        }
#else
        repair_allocation_contexts (TRUE);
#endif //MULTIPLE_HEAPS
        violated_p = arena_count_violation();
        if (arena_verify_miss_p)
        {
            arena_verify_miss_p = false;
            arena_count (arena_cnt_check_misses, 1);
            violated_p = true;
        }
    }
    return violated_p;
}

// Called by a check that found a violation of the given arena_violation_kind.
// Returns true in counting mode (the first kind found is kept and the caller
// carries on); in mode 1 returns false and the caller terminates the process.
bool gc_heap::arena_note_violation (int kind)
{
    if (!arena_verify_count_p)
    {
        return false;
    }

    if (arena_verify_found == arena_violation_none)
    {
        arena_verify_found = kind;
    }
    return true;
}

// After a check: counts the violation it found, if any (counters 37 and 38),
// and clears it. Returns true when there was one.
bool gc_heap::arena_count_violation()
{
    int kind = arena_verify_found;
    if (kind == arena_violation_none)
    {
        return false;
    }

    arena_verify_found = arena_violation_none;
    arena_count (arena_cnt_violating_closes, 1);
    if (kind == arena_violation_heap)
    {
        arena_count (arena_cnt_violations_heap, 1);
    }
    if (arena_safe_check_p)
    {
        // Safe reset decided to reset this scope: an escape was missed.
        arena_count (arena_cnt_safe_misses, 1);
    }
    return true;
}

// Reports a reference the oracle found into a scope decided to reset (a missed
// escape, by its arena_violation_kind) and terminates the process. Mode 1
// checks only closes decided to reset.
void gc_heap::arena_violation (int violation_kind, const char* kind, void* where, uint8_t* target)
{
    assert (arena_safe_check_p);
    static const char* const kind_names[] = { "none", "heap", "stack", "handle", "syncblock" };
    assert ((violation_kind > arena_violation_none) && (violation_kind <= arena_violation_syncblock));
    fprintf (stderr,
        "ARENA SAFE RESET MISS %s: %s %p refers to %p in an arena scope with no recorded escape that is being reset\n",
        kind_names[violation_kind], kind, where, (void*)target);
    fflush (stderr);
    FATAL_GC_ERROR();
}

// promote_func for the stack scan of the reuse oracle: any root, interior or
// not, that points into the closing scope's regions.
void gc_heap::arena_check_stack_root (Object** ppObject, ScanContext* sc, uint32_t flags)
{
    uint8_t* o = (uint8_t*)*ppObject;
    if (arena_owns_p (arena_verify_target, o))
    {
        if ((arena_verify_check_thread != nullptr) && (sc->thread_under_crawl == arena_verify_check_thread))
        {
            // A root of the closing thread (a stack slot or register, an
            // explicit frame, an exception in flight, the tail call buffer or
            // thread statics: GcScanRoots reports them all as this thread's)
            // that the close check did not see.
            if (arena_verify_count_p)
            {
                arena_verify_miss_p = true;
                return;
            }
            fprintf (stderr, "ARENA SAFE RESET MISS stack: root %p of the closing thread %p (flags 0x%x%s%s, home heap scan %d of %d) refers to %p in a scope the close check reset\n",
                (void*)ppObject, (void*)sc->thread_under_crawl, flags,
                ((flags & GC_CALL_INTERIOR) ? " interior" : ""), ((flags & GC_CALL_PINNED) ? " pinned" : ""),
                sc->thread_number, sc->thread_count, (void*)o);
            fflush (stderr);
            FATAL_GC_ERROR();
        }
        if (arena_note_violation (arena_violation_stack))
        {
            return;
        }
        fprintf (stderr, "ARENA SAFE RESET MISS stack: stack root of thread %p (flags 0x%x%s%s, home heap scan %d of %d)\n",
            (void*)sc->thread_under_crawl, flags,
            ((flags & GC_CALL_INTERIOR) ? " interior" : ""), ((flags & GC_CALL_PINNED) ? " pinned" : ""),
            sc->thread_number, sc->thread_count);
        arena_violation (arena_violation_stack, "stack slot", (void*)ppObject, o);
    }
}

// handle_scan_fn for the reuse oracle: a handle of any kind whose object (or,
// for a dependent handle, either object) is in the closing scope.
void gc_heap::arena_check_handle (Object** pRef, Object* pSec, uint32_t flags, ScanContext* sc, bool isDependent)
{
    UNREFERENCED_PARAMETER(sc);
    const char* kind = isDependent ? "dependent handle" :
                       ((flags & kEtwGCRootFlagsPinning) ? "pinned handle" :
                        ((flags & kEtwGCRootFlagsRefCounted) ? "ref-counted handle" :
                         ((flags & kEtwGCRootFlagsWeakRef) ? "weak handle" : "strong handle")));
    if (arena_owns_p (arena_verify_target, (uint8_t*)*pRef))
    {
        if (arena_note_violation (arena_violation_handle))
        {
            return;
        }
        arena_violation (arena_violation_handle, kind, (void*)pRef, (uint8_t*)*pRef);
    }
    if (isDependent && arena_owns_p (arena_verify_target, (uint8_t*)pSec))
    {
        if (arena_note_violation (arena_violation_handle))
        {
            return;
        }
        arena_violation (arena_violation_handle, "dependent handle (secondary)", (void*)pRef, (uint8_t*)pSec);
    }
}

// The checks beyond the heap (arena_check_heap): stack
// roots of every thread, every handle, and sync block indices of the scope's
// objects. The EE is suspended and every allocation context is fixed.
void gc_heap::arena_check_strict (arena_state* arena)
{
    arena_verify_target = arena;

    // Stack roots (with thread statics and other EE roots the scan reports).
    // The closing thread is walked from its top frame like a thread doing a
    // GC.Collect. The EE scans a thread only for the GC thread number of its
    // home heap (GCHeap::IsThreadUsingAllocationContextHeap), so with server
    // GC every heap number in service is scanned, as a GC's mark phase does.
#ifdef MULTIPLE_HEAPS
    int scan_count = n_heaps;
    // A condemned generation below max_generation keeps the EE from also
    // enumerating the statics' pinned holder arrays here, which server GC
    // does only on its GC threads (SystemDomain::EnumAllStaticGCRefs asserts
    // that). Workstation GC never enumerates them in GcScanRoots either: they
    // are pinned-heap objects, and arena_check_heap walks them as heap
    // objects. The condemned generation has no other use in GcScanRoots.
    int scan_condemned = max_generation - 1;
#else
    int scan_count = 1;
    int scan_condemned = max_generation;
#endif //MULTIPLE_HEAPS
    for (int scan_number = 0; scan_number < scan_count; scan_number++)
    {
        ScanContext sc;
        sc.thread_number = scan_number;
        sc.thread_count = scan_count;
        sc.promotion = TRUE;
        sc.concurrent = FALSE;
        GCToEEInterface::GcScanRoots (&gc_heap::arena_check_stack_root, scan_condemned, max_generation, &sc);
    }

    // Sync block indices (see BIT_SBLK_IS_HASH_OR_SYNCBLKINDEX and
    // BIT_SBLK_IS_HASHCODE in vm/syncblk.h): the sync block table refers to
    // the object.
    const uint32_t is_hash_or_syncblkindex = 0x08000000;
    const uint32_t is_hashcode = 0x04000000;
    for (heap_segment* region = arena->head; region != nullptr; region = heap_segment_next (region))
    {
        uint8_t* o = heap_segment_mem (region);
        uint8_t* end = heap_segment_allocated (region);
        while (o < end)
        {
            size_t s = size (o);
            uint32_t bits = ((CObjectHeader*)o)->GetHeader()->GetBits();
            if (!((CObjectHeader*)o)->IsFree() &&
                ((bits & (is_hash_or_syncblkindex | is_hashcode)) == is_hash_or_syncblkindex))
            {
                if (!arena_note_violation (arena_violation_syncblock))
                {
                    arena_violation (arena_violation_syncblock, "sync block entry of object", (void*)o, o);
                }
            }
            o += Align (s);
        }
    }

    if (arena_verify_found != arena_violation_none)
    {
        // Counting mode: the first kind is found.
        arena_verify_target = nullptr;
        return;
    }

    // Handles of every type, including weak, pinned and dependent ones.
    ScanContext hsc;
    hsc.thread_number = 0;
    hsc.thread_count = 1;
    hsc.promotion = TRUE;
    GCScan::GcScanHandlesForProfilerAndETW (max_generation, &hsc, &gc_heap::arena_check_handle);
    GCScan::GcScanDependentHandlesForProfilerAndETW (max_generation, &hsc, &gc_heap::arena_check_handle);

    arena_verify_target = nullptr;
}

void gc_heap::arena_verify_restart()
{
    GCToEEInterface::RestartEE (TRUE);
    // Before gc_done is set: an allocation that found this suspension in
    // progress and waited for it sees the count change (allocate_more_space).
    arena_verify_suspensions++;
    gc_started = FALSE;
#ifdef MULTIPLE_HEAPS
    for (int i = 0; i < n_heaps; i++)
    {
        g_heaps[i]->set_gc_done();
    }
#else
    set_gc_done();
#endif //MULTIPLE_HEAPS
    leave_spin_lock (&gc_lock);
}
#endif //ARENA_CHECKER

// Called on the owning thread in cooperative mode right after a fold outside
// a GC (scope exit or spill), holding more_space_lock_soh and never while
// arena_verify_suspend has the EE suspended. The fold charged the folded bytes
// to the gen0 budget; when that exhausts it, this starts the gen0 GC that the
// next ordinary gen0 allocation would start, the same way
// try_allocate_more_space does (workstation GC keeps the allocation lock held
// across the GC). Without it a thread that allocates only inside scopes never
// takes the gen0 slow path and gen0 GCs run far apart.
void gc_heap::arena_pace_gen0()
{
    if (settings.pause_mode == pause_no_gc)
    {
        return;
    }

    dynamic_data* dd0 = dynamic_data_of (0);
    if (dd_new_allocation (dd0) > 0)
    {
        return;
    }

    if (arena_trigger_gen0())
    {
        arena_count (arena_cnt_gcs_paced, 1);
    }
}

// Starts the gen0 GC an ordinary gen0 allocation that found the budget
// exhausted would start. In cooperative mode, never under the oracle's
// suspension. Returns true if a GC ran.
// Workstation GC: holding more_space_lock_soh, which it keeps across the GC,
// the same way try_allocate_more_space does.
// Server GC: without any allocation lock. trigger_gc_for_alloc would drop it
// around the GC anyway (and might not get the same heap's lock back), so the
// GC is started directly. A GC also runs every other heap, as when any heap's
// budget runs out.
bool gc_heap::arena_trigger_gen0()
{
#ifdef MULTIPLE_HEAPS
    dynamic_data* dd0_h0 = g_heaps[0]->dynamic_data_of (0);
    size_t collection_count = dd_collection_count (dd0_h0);
    vm_heap->GarbageCollectGeneration (0, reason_alloc_soh);
    return (dd_collection_count (dd0_h0) != collection_count);
#else
    dynamic_data* dd0 = dynamic_data_of (0);
    size_t collection_count = dd_collection_count (dd0);
    enter_msl_status msl_status = trigger_gc_for_alloc (0, reason_alloc_soh, &more_space_lock_soh, false, mt_try_budget);
    if (msl_status != msl_entered)
    {
        // Workstation GC never gives up the allocation lock here.
        FATAL_GC_ERROR();
    }

    return (dd_collection_count (dd0) != collection_count);
#endif //MULTIPLE_HEAPS
}

// Called by arena_try_allocate, holding more_space_lock_soh, when no free
// region is left for an active scope: starts the gen0 GC that gives the
// regions of earlier folds back, and releases the lock. In cooperative mode,
// never under the oracle's suspension.
// Workstation GC: the lock is kept across the GC, as arena_trigger_gen0 does.
// Server GC: the lock is released first; the GC starts without any allocation
// lock (a thread that finds a GC in progress waits for it instead).
void gc_heap::arena_gc_for_region()
{
#ifdef MULTIPLE_HEAPS
    leave_spin_lock (&more_space_lock_soh);
    bool ran_p = (settings.pause_mode != pause_no_gc) && arena_trigger_gen0();
#else
    bool ran_p = (settings.pause_mode != pause_no_gc) && arena_trigger_gen0();
    leave_spin_lock (&more_space_lock_soh);
#endif //MULTIPLE_HEAPS
    if (ran_p)
    {
        arena_count (arena_cnt_gcs_no_region, 1);
    }
    // The GC that ran (this one, or one this thread waited for). Word-sized,
    // written without a lock: a stale read only lets one more GC through.
    arena_region_gc_index = (size_t)settings.gc_index;
}

// Reset budget (arena_reset_gc_budget): true when the bytes of scope objects
// reset at close since the last GC began have reached the budget. A read
// without the lock; arena_pace_reset_budget reads it again under the lock.
bool gc_heap::arena_reset_budget_reached_p()
{
    return (VolatileLoadWithoutBarrier (&arena_reset_bytes_since_gc) >=
            (int64_t)VolatileLoadWithoutBarrier (&arena_reset_gc_budget));
}

// Sets the reset budget at the end of every blocking collection (collect.cpp),
// on each heap in server GC; the value is one process-wide figure, and every
// heap reads the same memory load and joined gen0 budgets, so the writes agree.
// The rule: a fixed 1 GB backstop, and one gen0 budget (summed over heaps) at
// or above the high memory load threshold (or low memory).
// Why not more often (decided 2026-12-11 on measurement, STRIP-NOTES (e)): in
// stock .NET a collection is triggered by allocation that counts against the
// gen0 budget; a program that allocates little collects rarely and its
// finalizers wait accordingly; finalization timing is not a guarantee. A reset
// scope's bytes are memory reused, not allocation that needs collecting, and
// everything allocated outside scopes still charges gen0 exactly as in stock.
// So a program that allocates mostly inside resetting scopes behaves like a
// program that allocates less, which is the benefit, not a behaviour change.
// The 1 GB backstop bounds the extreme (a program allocating only inside
// resetting scopes). Under memory pressure a collection is what returns
// memory, so the budget drops to one gen0 budget there. Four gen0 budgets
// (the rule merged from t3/arena-min-budget) cost the scoped ASP.NET endpoint
// 23 % of its requests per second and raised its pause share from 2.1 to
// 20.5 % on workstation GC.
// P1/P2: the budget only decides when a close starts an ordinary gen0 GC; no
// value can free, keep or move an object, and a stale read only starts one GC
// too many or too few.
void gc_heap::arena_update_reset_gc_budget()
{
    const size_t backstop = (size_t)0x40000000;
    size_t budget = backstop;
    if (dt_high_memory_load_p())
    {
#ifdef MULTIPLE_HEAPS
        size_t gen0_budget = 0;
        for (int i = 0; i < n_heaps; i++)
        {
            gen0_budget += dd_desired_allocation (g_heaps[i]->dynamic_data_of (0));
        }
#else
        size_t gen0_budget = dd_desired_allocation (dynamic_data_of (0));
#endif //MULTIPLE_HEAPS
        budget = min (gen0_budget, backstop);
    }
    VolatileStoreWithoutBarrier (&arena_reset_gc_budget, budget);
}

// Called on the closing thread in cooperative mode after a close that did not
// fold (reset, or nothing to do), holding more_space_lock_soh (workstation GC;
// server GC holds no allocation lock) and never while arena_verify_suspend has
// the EE suspended. A reset charges nothing to the
// gen0 budget (the memory is reused at once), so a thread whose scopes all
// reset would never start a GC, and code that waits for one by allocating
// garbage inside such scopes would wait for ever. Once the bytes reset since the last
// GC reach the budget, this starts an ordinary gen0 GC through the same path
// as arena_pace_gen0. The close is complete by then: the budget never takes
// part in the decision to reset or fold. Several threads may cross the budget
// together; the first one's GC clears the count, so the others, re-reading it
// under the lock, start none.
// Server GC: the count and the budget are global, not per heap. A reset
// charges no heap's budget, and every server GC collects every heap (and
// clears the count in its joined section), so "bytes reset since the last
// GC" is one process-wide figure, as in workstation GC. Threads that cross
// the budget together each call GarbageCollectGeneration, which starts no
// second GC for a caller that was waiting for gc_lock while the first one
// ran; a thread that read the count just before another thread's GC cleared
// it can still start one extra gen0 GC (there is no allocation lock to
// re-read it under).
void gc_heap::arena_pace_reset_budget()
{
    if (!arena_reset_budget_reached_p() || (settings.pause_mode == pause_no_gc))
    {
        return;
    }

    arena_trigger_gen0();
}

// Bytes in use in the regions of open arenas. These regions are on no
// generation list, so heap size reporting (GC.GetTotalMemory and the heap size
// recorded for each GC) adds this. Not used for tuning or budgets. The caller
// has the EE suspended (the GC's own record) or holds the list lock
// (GCHeap::GetTotalBytesInUse, arena_enter_list_lock), which is not the same
// lock in the two GCs:
// - workstation GC: more_space_lock_soh, which every change to the list and
//   every change to a region chain that adds or frees a region holds;
// - server GC: arena_list_lock, which only keeps the list and its states
//   alive. A region chain changes under its own heap's more_space_lock_soh,
//   which the reader does not hold, so a chain can change during the walk.
// In both, a thread enters and resets a scope in its cached region without any
// lock. A concurrent reader may then see a region as part of a chain or not,
// and read its allocated mid-update, which only makes the reported size
// approximate (heap_segment structures are never freed). A cached
// idle region is empty and adds nothing. The region the owner allocates in
// is counted up to the owner's allocation pointer, not to its allocated (which
// is the end of the quantum handed out); the pointer is read
// without synchronization, so this too is approximate.
size_t gc_heap::arena_open_used_bytes()
{
    if (!arena_any_busy_p())
    {
        return 0;
    }

    size_t used = 0;
    for (arena_state* arena = arena_open_list; arena != nullptr; arena = arena->next_open)
    {
        if (arena->state != arena_active)
        {
            continue;
        }

        // While an allocation is diverted the arena quantum was trimmed and the
        // context holds a gen0 quantum.
        uint8_t* point = arena->diverting ? nullptr : VolatileLoadWithoutBarrier (&arena->owner->alloc_ptr);
        for (heap_segment* region = arena->head; region != nullptr; region = heap_segment_next (region))
        {
            uint8_t* mem = heap_segment_mem (region);
            uint8_t* end = heap_segment_allocated (region);
            if ((point >= mem) && (point < end))
            {
                // The context's quantum is always the last one handed out
                // in its region, so nothing above the pointer is allocated.
                end = point;
            }
            used += end - mem;
        }
    }
    return used;
}

// Arena regions are on no generation list; account for their committed bytes
// so that committed-bytes verification still balances. EE suspended.
void gc_heap::arena_accumulate_committed_bytes (size_t& committed_bytes, size_t& mark_array_committed_bytes)
{
#ifdef ARENA_CHECKER
    // Quarantined regions (GCArenaPoisonReset) keep their committed size in
    // the books even when mode 2 has decommitted them.
    for (size_t i = 0; i < arena_quarantine_count; i++)
    {
        heap_segment* region = arena_quarantine[(arena_quarantine_first + i) % arena_quarantine_capacity].region;
        assert (heap_segment_next (region) == nullptr);
#ifdef MULTIPLE_HEAPS
        // Called for each heap: counts the quarantined regions this heap owns.
        if (heap_segment_heap (region) != this)
        {
            continue;
        }
#endif //MULTIPLE_HEAPS
        accumulate_committed_bytes (region, committed_bytes, mark_array_committed_bytes);
    }
#endif //ARENA_CHECKER

    if (!arena_any_busy_p())
    {
        return;
    }

    for (arena_state* arena = arena_open_list; arena != nullptr; arena = arena->next_open)
    {
#ifdef MULTIPLE_HEAPS
        // Called for each heap: counts the regions this heap owns.
        if (arena->heap != this)
        {
            continue;
        }
#endif //MULTIPLE_HEAPS
        accumulate_committed_bytes (arena->head, committed_bytes, mark_array_committed_bytes);
        if (arena->cached != nullptr)
        {
            // accumulate_committed_bytes follows heap_segment_next, which is
            // null for a cached region.
            assert (heap_segment_next (arena->cached) == nullptr);
            accumulate_committed_bytes (arena->cached, committed_bytes, mark_array_committed_bytes);
        }
    }
}

#endif //ARENA_SCOPES

} // namespace SVR/WKS
